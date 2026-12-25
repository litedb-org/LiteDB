using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Loops that change included documents: a returned row matches the conditions with the document it shows.
    /// </summary>
    public class Issue3195_Include_Tests
    {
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
            BsonDocument Row(int id, int other) => new BsonDocument { ["_id"] = id, ["o"] = new BsonDocument { ["$id"] = other, ["$ref"] = id % 2 == 0 ? "others" : "OTHERS" } };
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
        public void Projected_includes_see_the_writes_of_the_loop_when_they_come_back_to_a_collection()
        {
            using var db = new LiteDatabase(":memory:");
            var col = db.GetCollection("rows");
            foreach (var name in new[] { "a", "b" }) db.GetCollection(name).Insert(new BsonDocument { ["_id"] = 1, ["v"] = 1 });
            col.Insert(Enumerable.Range(1, 4).Select(i => new BsonDocument { ["_id"] = i, ["o"] = new BsonDocument { ["$id"] = 1, ["$ref"] = i % 2 == 1 ? "a" : "b" } }));
            var seen = new List<int>();

            db.BeginTrans();
            col.Update(col.FindById(1));
            foreach (var row in col.Query().Include("$.o").ToEnumerable())
            {
                seen.Add(row["o"]["v"]);
                if (seen.Count == 1) db.GetCollection("a").Update(new BsonDocument { ["_id"] = 1, ["v"] = 2 });
            }
            db.Commit();

            seen.Should().Equal(1, 1, 2, 1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Sorted_rows_are_tested_once_unless_an_included_document_changes(bool rowsWritten)
        {
            using var db = new LiteDatabase(":memory:");
            var others = db.GetCollection("others");
            var col = db.GetCollection("rows");
            others.Insert(new BsonDocument { ["_id"] = 1, ["v"] = 0 });
            col.Insert(Enumerable.Range(1, 2000).Select(i => new BsonDocument { ["_id"] = i, ["o"] = new BsonDocument { ["$id"] = 1, ["$ref"] = "others" } }));

            db.BeginTrans();
            others.Update(new BsonDocument { ["_id"] = 1, ["v"] = 0 });
            if (rowsWritten) col.Update(col.FindById(1));
            var seen = col.Query().Include("$.o").Where("RANDOM(0, 2) = 0 AND $.o.v = 0").OrderBy("_id + 0").ToEnumerable().Count();
            db.Commit();

            // about 1000; a second test would leave about 500
            seen.Should().BeInRange(800, 1200);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Parameters_changed_in_the_loop_do_not_change_rows_with_includes(bool changeIncluded)
        {
            using var db = new LiteDatabase(":memory:");
            var others = db.GetCollection("others");
            var col = db.GetCollection("rows");
            others.Insert(new BsonDocument { ["_id"] = 1, ["v"] = 0 });
            col.Insert(Enumerable.Range(1, 6).Select(i => new BsonDocument { ["_id"] = i, ["p"] = i % 2, ["o"] = new BsonDocument { ["$id"] = 1, ["$ref"] = "others" } }));
            var condition = BsonExpression.Create("p = @0 AND $.o.v = 0", 1);
            var seen = new List<int>();

            db.BeginTrans();
            others.Insert(new BsonDocument { ["_id"] = 9 });
            foreach (var row in col.Query().Include("$.o").Where(condition).OrderBy("_id + 0").ToEnumerable())
            {
                seen.Add(row["_id"]);
                condition.Parameters["0"] = 0;
                if (changeIncluded) others.Update(new BsonDocument { ["_id"] = 9, ["v"] = seen.Count });
            }
            db.Commit();

            seen.Should().Equal(1, 3, 5);
        }
    }
}
