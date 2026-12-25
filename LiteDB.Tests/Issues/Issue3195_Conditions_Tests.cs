using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The conditions of a query whose rows change while it is open: errors, included documents, reused queries, vectors.
    /// </summary>
    public class Issue3195_Conditions_Tests
    {
        // the condition fails with an exception for the short text of row 9
        private static ILiteCollection<BsonDocument> FillWithBadRow(ILiteDatabase db)
        {
            var col = db.GetCollection("rows");
            db.BeginTrans();
            for (var i = 1; i <= 10; i++) col.Insert(new BsonDocument { ["_id"] = i, ["t"] = i == 9 ? "zz" : "2020-01-01" });
            return col;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Condition_that_fails_for_a_later_row_fails_the_loop_and_not_the_change(bool grouped)
        {
            using var db = new LiteDatabase(":memory:");
            var col = FillWithBadRow(db);
            var seen = new List<int>();

            Action loop = () =>
            {
                var rows = grouped ? col.Query().Where("SUBSTRING(t, 0, 4) = '2020'").GroupBy("_id").Select("{ _id: @key }").ToEnumerable() :
                    col.Find("SUBSTRING(t, 0, 4) = '2020'");

                foreach (var row in rows)
                {
                    seen.Add(row["_id"]);
                    if (row["_id"] == 3) col.Delete(5).Should().BeTrue();
                }
            };

            loop.Should().Throw<ArgumentOutOfRangeException>();
            // a group is complete only when the row after it was read
            seen.Should().Equal(grouped ? new[] { 1, 2, 3, 4, 5, 6, 7 } : new[] { 1, 2, 3, 4, 6, 7, 8 });
            db.Commit().Should().BeTrue("a failed query does not end the transaction");
            col.Count().Should().Be(9);
        }

        [Fact]
        public void Condition_that_builds_a_too_long_text_fails_the_loop_and_not_the_change()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            var seen = new List<int>();
            db.BeginTrans();
            for (var i = 1; i <= 10; i++) col.Insert(new BsonDocument { ["_id"] = i, ["w"] = i == 9 ? int.MaxValue : 5 });

            Action loop = () =>
            {
                foreach (var row in col.Find("LENGTH(LPAD('a', w, 'x')) > 0"))
                {
                    seen.Add(row["_id"]);
                    if (seen.Count == 2) col.Delete(5).Should().BeTrue();
                }
            };

            // the text has too many characters for .NET; the process has memory left
            loop.Should().Throw<OutOfMemoryException>();
            seen.Should().Equal(1, 2, 3, 4, 6, 7, 8);
            db.Commit().Should().BeTrue();
        }

        [Fact]
        public void Loop_that_ends_before_a_failing_row_succeeds()
        {
            using var db = new LiteDatabase(":memory:");
            var col = FillWithBadRow(db);

            foreach (var row in col.Find("SUBSTRING(t, 0, 4) = '2020'"))
            {
                col.Insert(new BsonDocument { ["_id"] = 50, ["t"] = "2020" });
                break;
            }

            db.Commit().Should().BeTrue();
            col.Count().Should().Be(11);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Returned_rows_match_a_condition_on_a_changed_included_document(bool changeRow, bool sorted)
        {
            using var db = new LiteDatabase(":memory:");
            var others = db.GetCollection("others");
            var col = db.GetCollection("rows");
            others.Insert(new BsonDocument { ["_id"] = 1, ["v"] = 1 });
            others.Insert(new BsonDocument { ["_id"] = 2, ["v"] = 1 });
            col.Insert(Enumerable.Range(1, 8).Select(i => new BsonDocument
            {
                ["_id"] = i, ["o"] = new BsonDocument { ["$id"] = 1 + i % 2, ["$ref"] = "others" }
            }));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            others.Update(others.FindById(1));
            var query = col.Query().Include("$.o").Where("$.o.v = 1");
            if (sorted) query.OrderBy("_id + 0");
            foreach (var row in query.ToEnumerable())
            {
                row["o"]["v"].AsInt32.Should().Be(1);
                seen.Add(row["_id"]);
                if (seen.Count != 3) continue;
                if (changeRow) col.Insert(new BsonDocument { ["_id"] = 100 });
                others.Update(new BsonDocument { ["_id"] = 1, ["v"] = 2 });
            }
            db.Commit();

            // even rows refer to document 1
            seen.Should().Equal(1, 2, 3, 5, 7);
        }

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 1)]
        [InlineData(false, 5)]
        [InlineData(true, 5)]
        public void Included_collection_first_written_in_the_loop_keeps_its_view(bool sorted, int before)
        {
            using var db = new LiteDatabase(":memory:");
            var others = db.GetCollection("others");
            var col = db.GetCollection("rows");
            BsonDocument Row(int id, int other) => new BsonDocument { ["_id"] = id, ["o"] = new BsonDocument { ["$id"] = other, ["$ref"] = "others" } };
            others.Insert(new BsonDocument { ["_id"] = 1, ["v"] = 1 });
            others.Insert(new BsonDocument { ["_id"] = 2, ["v"] = before });
            col.Insert(Enumerable.Range(1, 6).Select(i => Row(i, 1)));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(Row(1, 1));
            var query = col.Query().Include("$.o").Where("$.o.v = 1");
            if (sorted) query.OrderBy("_id + 0");
            foreach (var row in query.ToEnumerable())
            {
                row["o"]["v"].AsInt32.Should().Be(1, "row {0} must match as it is returned", row["_id"]);
                seen.Add(row["_id"]);
                if (seen.Count > 1) continue;
                others.Update(new BsonDocument { ["_id"] = 1, ["v"] = 9 });
                others.Update(new BsonDocument { ["_id"] = 2, ["v"] = 1 });
                col.Update(Row(4, 2));
            }
            db.Commit();

            seen.Should().Equal(before == 1 ? new[] { 1, 2, 3, 4, 5, 6 } : new[] { 1, 2, 3, 5, 6 });
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Sorted_rows_match_a_condition_on_an_included_collection_written_before(bool rowsWritten, bool limited)
        {
            using var db = new LiteDatabase(":memory:");
            var others = db.GetCollection("others");
            var col = db.GetCollection("rows");
            for (var i = 1; i <= 4; i++)
            {
                others.Insert(new BsonDocument { ["_id"] = i, ["v"] = 0 });
                col.Insert(new BsonDocument { ["_id"] = i, ["o"] = new BsonDocument { ["$id"] = i, ["$ref"] = "others" } });
            }
            var seen = new List<int>();

            db.BeginTrans();
            others.Insert(new BsonDocument { ["_id"] = 9 });
            if (rowsWritten) col.Update(col.FindById(1));
            var query = col.Query().Include("$.o").Where("$.o.v = 0").OrderBy("_id + 0");
            foreach (var row in (limited ? query.Limit(100) : query).ToEnumerable())
            {
                row["o"]["v"].AsInt32.Should().Be(0);
                seen.Add(row["_id"]);
                if (seen.Count == 1) others.Update(new BsonDocument { ["_id"] = 3, ["v"] = 5 });
            }
            db.Commit();

            seen.Should().Equal(1, 2, 4);
        }

        [Fact]
        public void Changed_row_outside_the_index_range_is_not_tested_with_the_filter()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.EnsureIndex("n");
            col.Insert(Enumerable.Range(1, 10).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i, ["t"] = "2020-01" }));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(10));
            foreach (var row in col.Find("SUBSTRING(t, 0, 4) = '2020' AND n < 9"))
            {
                seen.Add(row["_id"]);
                // the filter fails for this text, but its row is no longer in the range
                if (seen.Count == 1) col.Update(new BsonDocument { ["_id"] = 5, ["n"] = 50, ["t"] = "z" });
            }
            db.Commit();

            seen.Should().Equal(1, 2, 3, 4, 6, 7, 8);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Parameters_changed_in_the_loop_do_not_change_the_open_result(bool indexed)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            if (indexed) col.EnsureIndex("n");
            col.Insert(Enumerable.Range(1, 10).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i }));
            var ids = new BsonArray(Enumerable.Range(1, 8).Select(x => new BsonValue(x)));
            var condition = BsonExpression.Create("n IN @0 AND n != @1", ids, 2);
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.Find(condition))
            {
                seen.Add(row["_id"]);
                if (seen.Count == 1) { condition.Parameters["1"] = 4; ids.Remove(5); }
                if (seen.Count == 2) col.UpdateMany("{ q: 1 }", "n > 5").Should().Be(5);
                if (seen.Count == 3) ids.Clear();
            }
            db.Commit();

            seen.Should().Equal(1, 3, 4, 5, 6, 7, 8);
        }

        [Fact]
        public void Document_parameter_changed_in_the_loop_does_not_change_the_open_result()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 6).Select(i => new BsonDocument { ["_id"] = i, ["sub"] = new BsonDocument { ["a"] = 1 } }));
            var parameter = new BsonDocument { ["a"] = 1 };
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.Find(BsonExpression.Create("sub = @0", new BsonValue[] { parameter })))
            {
                seen.Add(row["_id"]);
                parameter["a"] = 2;
            }
            db.Commit();

            seen.Should().Equal(1, 2, 3, 4, 5, 6);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Query_reused_inside_its_own_loop_does_not_change_the_open_result(bool indexed)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            if (indexed) col.EnsureIndex("n");
            col.Insert(Enumerable.Range(1, 10).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i }));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            var query = col.Query().Where("n > 0");
            foreach (var row in query.ToEnumerable())
            {
                seen.Add(row["_id"]);
                if (seen.Count > 1) continue;
                col.UpdateMany("{ v: 1 }", "n = 5").Should().Be(1);
                query.Where("n > 8").Count().Should().Be(2);
            }
            db.Commit();

            seen.Should().Equal(Enumerable.Range(1, 10));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Expression_with_new_parameters_does_not_change_the_open_results(bool indexed)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            if (indexed) col.EnsureIndex("parent");
            col.Insert(Enumerable.Range(1, 10).Select(i => new BsonDocument { ["_id"] = i, ["parent"] = i / 3 }));
            var children = BsonExpression.Create("parent = @0", 0);
            var seen = new List<int>();

            void Walk(int id)
            {
                children.Parameters["0"] = id;
                foreach (var row in col.Find(children))
                {
                    seen.Add(row["_id"]);
                    col.UpdateMany("{ seen: true }", BsonExpression.Create("parent = @0", id));
                    Walk(row["_id"]);
                }
            }

            db.BeginTrans();
            col.Update(col.FindById(1));
            Walk(0);
            db.Commit();

            seen.Should().BeEquivalentTo(Enumerable.Range(1, 10)).And.OnlyHaveUniqueItems();
        }

        [Fact]
        public void Vector_that_moves_within_the_distance_of_its_index_is_returned()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            BsonDocument Row(int id, float x, float y) => new BsonDocument { ["_id"] = id, ["v"] = new BsonVector(new[] { x, y }) };
            col.Insert(new[] { Row(1, 0.1f, 0f), Row(2, 0.2f, 0f), Row(3, 0.3f, 0f) });
            col.EnsureIndex("v", "$.v", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(3));
            foreach (var row in col.Query().WhereNear("$.v", new[] { 0.1f, 0f }, 0.95).ToEnumerable())
            {
                seen.Add(row["_id"]);
                // still near, but at a right angle: its cosine distance is 1
                if (seen.Count == 1) col.Update(Row(2, 0f, 0.2f));
            }
            db.Commit();

            seen.Should().Equal(1, 2, 3);
        }
    }
}
