using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The conditions of a query whose rows change while it is open: errors, reused queries and parameters, vectors.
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

            // the text has too many characters for .NET; the process has memory left. .NET on arm64 reports it as an overflow
            loop.Should().Throw<Exception>().Which.Should().Match(x => x is OutOfMemoryException || x is OverflowException);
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
        [InlineData(DateTimeKind.Utc)]
        [InlineData(DateTimeKind.Unspecified)]
        public void Row_that_keeps_its_computed_index_key_is_returned_after_another_field_changed(DateTimeKind kind)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            // the index has the kind of the dates that the database returns, not the one of the caller's date
            var key = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Local).ToString("%K");
            col.EnsureIndex("kind", "FORMAT($.d, '%K')");
            BsonDocument Row(int id, int x) => new BsonDocument { ["_id"] = id, ["d"] = new DateTime(2024, 1, 2, 3, 4, 5, kind), ["x"] = x };
            var seen = new List<int>();

            db.BeginTrans();
            for (var i = 1; i <= 4; i++) col.Insert(Row(i, 0));
            var condition = BsonExpression.Create("FORMAT($.d, '%K') = @0", key);
            col.Query().Where(condition).GetPlan()["index"]["name"].AsString.Should().Be("kind");
            col.Count(condition).Should().Be(4);
            foreach (var row in col.Find(condition))
            {
                seen.Add(row["_id"]);
                if (seen.Count == 1) for (var i = 1; i <= 4; i++) if (i != seen[0]) col.Update(Row(i, 1));
            }
            col.Count(condition).Should().Be(4);
            db.Commit();

            seen.Should().BeEquivalentTo(new[] { 1, 2, 3, 4 });
        }

        [Fact]
        public void Changed_row_without_a_key_for_a_dropped_index_is_left_out()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.EnsureIndex("year", "SUBSTRING($.t, 0, 4)");
            col.Insert(Enumerable.Range(1, 6).Select(i => new BsonDocument { ["_id"] = i, ["t"] = "2020-01" }));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.Find("SUBSTRING($.t, 0, 4) = '2020'"))
            {
                seen.Add(row["_id"]);
                if (seen.Count > 1) continue;
                col.DropIndex("year");
                col.Update(new BsonDocument { ["_id"] = seen[0] == 4 ? 5 : 4, ["t"] = "z" });
            }
            db.Commit().Should().BeTrue();

            seen.Should().BeEquivalentTo(Enumerable.Range(1, 6).Where(x => x != (seen[0] == 4 ? 5 : 4)));
        }

        [Fact]
        public void Values_selected_from_all_rows_are_those_of_the_start()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 10).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i }));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            using (var reader = col.Query().Select("*.n").ExecuteReader())
            {
                while (reader.Read())
                {
                    seen.Add(reader.Current.IsDocument ? reader.Current["n"] : reader.Current);
                    if (seen.Count != 3) continue;
                    col.Delete(4);
                    col.Insert(new BsonDocument { ["_id"] = 100, ["n"] = 100 });
                }
            }
            db.Commit();

            seen.Should().Equal(Enumerable.Range(1, 10));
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
        public void Parameter_compared_with_the_id_in_an_expression_is_kept()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 5).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i - 1 }));
            var condition = BsonExpression.Create("_id = n + @0", 1);
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.Find(condition))
            {
                seen.Add(row["_id"]);
                condition.Parameters["0"] = 0;
            }
            db.Commit();

            seen.Should().Equal(1, 2, 3, 4, 5);
        }

        [Fact]
        public void Parameter_of_a_group_key_changed_in_the_loop_does_not_change_the_groups()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 6).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i }));
            var key = BsonExpression.Create("n % @0", 3);
            var groups = new List<string>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var group in col.Query().GroupBy(key).Select("{ k: @key, c: COUNT(*) }").ToEnumerable())
            {
                groups.Add($"{group["k"].AsInt32}:{group["c"].AsInt32}");
                key.Parameters["0"] = 1;
                if (groups.Count == 1) col.Delete(4);
            }
            db.Commit();

            groups.Should().Equal("0:2", "1:2", "2:2");
        }

        [Theory]
        [InlineData("document")]
        [InlineData("nested")]
        [InlineData("array")]
        [InlineData("binary")]
        [InlineData("vector")]
        public void Content_of_a_parameter_changed_in_the_loop_does_not_change_the_open_result(string kind)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            var document = new BsonDocument { ["a"] = 1 };
            var binary = new byte[] { 1, 2 };
            var vector = new[] { 1f, 2f };
            BsonValue Value() => kind == "document" ? document :
                kind == "nested" ? new BsonDocument { ["d"] = document } :
                kind == "array" ? new BsonArray { document } : kind == "binary" ? new BsonValue(binary) : new BsonVector(vector);
            col.Insert(Enumerable.Range(1, 6).Select(i => new BsonDocument { ["_id"] = i, ["x"] = Value() }));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.Find(BsonExpression.Create("x = @0", new[] { Value() })))
            {
                seen.Add(row["_id"]);
                document["a"] = 7;
                binary[0] = 7;
                vector[0] = 7;
            }
            db.Commit();

            seen.Should().Equal(1, 2, 3, 4, 5, 6);
        }

        [Theory]
        [InlineData("contains itself")]
        [InlineData("deep")]
        [InlineData("shared")]
        [InlineData("shared buffer")]
        public void Parameter_that_the_condition_does_not_use_can_have_any_content(string kind)
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            col.Insert(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["n"] = i }));
            var unused = new BsonArray();
            if (kind == "contains itself") unused.Add(new BsonDocument { ["a"] = unused });
            for (var i = 0; kind == "deep" && i < 200000; i++) unused = new BsonArray { unused };
            for (var i = 0; kind == "shared" && i < 60; i++) unused = new BsonArray { unused, unused };

            // 100 GB if it is copied for each reference
            var buffer = new byte[10_000_000];
            for (var i = 0; kind == "shared buffer" && i < 10000; i++) unused.Add(new BsonValue(buffer));

            db.BeginTrans();
            col.Update(col.FindById(1));
            col.Find(BsonExpression.Create("n > @0", new BsonValue[] { 1, unused })).Select(x => x["_id"].AsInt32).Should().Equal(2, 3);
            db.Commit();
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
