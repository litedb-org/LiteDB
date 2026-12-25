using System;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Loop guard, cost and order of a scan whose consumer changes the document it just returned.
    /// </summary>
    public class Issue3197_Limits_Tests
    {
        // The guard of a full index scan kept the limit it computed before the first change, and did not
        // allow for the scan passing the old entries of a document and later its new ones (last case: the new
        // entries take the slots of the old ones, so no page is added).
        [Theory]
        [InlineData("en-US/IgnoreCase", "%!", "a", "!", "z", 2, 1, 7000)]
        [InlineData("/OrdinalIgnoreCase", "half a pair", "\U0001F600", "", "\U00020000", 2, 1, 7000)]
        [InlineData("/Ordinal", "%!", "m", "!", "z", 400, 60, 60)]
        public void Update_that_adds_or_moves_many_entries_is_no_loop(string collation, string pattern, string start, string end, string moved, int documents, int before, int after)
        {
            if (pattern == "half a pair") pattern = "\ud83d%"; // test data cannot hold it
            var where = BsonExpression.Create("$.tags[*] ANY LIKE @0", new BsonValue(pattern));
            var change = BsonExpression.Create("{ tags: @0, changes: $.changes + 1 }", new BsonArray(Enumerable.Range(1, after).Select(i => new BsonValue(moved + (char)('0' + i)))));

            foreach (var name in new[] { "plain", "indexed" })
            {
                // the guard counts the pages of the whole file, so the control gets its own
                using var db = new LiteDatabase(new ConnectionString { Filename = ":memory:", Collation = new Collation(collation) });
                var rows = db.GetCollection(name);
                if (name == "indexed") rows.EnsureIndex("tags", "$.tags[*]");
                rows.Insert(Enumerable.Range(1, documents).Select(i => new BsonDocument
                {
                    // entries that do not match come first in the index
                    ["_id"] = i, ["changes"] = 0,
                    ["tags"] = new BsonArray(Enumerable.Range(2, before - 1).Select(x => new BsonValue("0" + (char)('0' + x))).Concat(new[] { new BsonValue(start + end) }))
                }));
                db.Checkpoint();

                if (name == "indexed") rows.Query().Where(where).GetPlan()["index"]["mode"].AsString.Should().StartWith("FULL INDEX SCAN(tags");
                rows.UpdateMany(change, where).Should().Be(documents, name);

                var stored = rows.FindAll().ToArray();
                stored.Should().HaveCount(documents);
                stored.Should().OnlyContain(x => x["changes"] == 1 && x["tags"].AsArray.Count == after);
                rows.Count(where).Should().Be(0);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Equal_keys_of_an_IN_query_come_in_the_order_of_the_scan(bool descending)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("tags", "$.tags[*]");
            foreach (var i in Enumerable.Range(1, 6)) rows.Insert(new BsonDocument { ["_id"] = i, ["tags"] = new BsonArray(i <= 3 ? 1 : 2, 100 + i) });

            db.BeginTrans();
            var query = rows.Query().Where("$.tags[*] ANY IN [1, 2]").OrderBy("$.tags[*]", descending ? Query.Descending : Query.Ascending).ForUpdate();
            var ids = query.ToArray().Select(x => x["_id"].AsInt32).ToArray();
            db.Rollback();

            ids.Should().Equal(descending ? new[] { 6, 5, 4, 3, 2, 1 } : new[] { 1, 2, 3, 4, 5, 6 });
        }

        [Fact]
        public void IN_query_steps_over_collation_equal_keys_of_one_document()
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = ":memory:", Collation = new Collation("/IgnoreCase") });
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("tags", "$.tags[*]");
            rows.Insert(Enumerable.Range(1, 3).Select(i => new BsonDocument { ["_id"] = i, ["tags"] = new BsonArray("a", "A", "b", "B", "c") }));

            rows.DeleteMany("$.tags[*] ANY IN ['A', 'b']").Should().Be(3);

            rows.Count().Should().Be(0);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void IN_query_reads_a_fixed_number_of_entries_per_value()
        {
            using var db = new LiteDatabase(":memory:");

            // Every entry read allocates its node. All entries belong to one document, so looking on past the
            // value that is sought reads 16 times as many entries for 4 times as many values. The random levels of
            // the index entries change the length of a search, so each number of values gets five indexes.
            var few = Scan(400);
            var many = Scan(1600);

            many.Should().BeLessThan(few * 8);

            long Scan(int count) => Enumerable.Range(0, 5).Min(index =>
            {
                var rows = db.GetCollection("rows" + count + "_" + index);
                var values = new BsonArray(Enumerable.Range(1, count).Select(i => new BsonValue(i)));
                var where = BsonExpression.Create("$.tags[*] ANY IN @0", values);
                rows.EnsureIndex("tags", "$.tags[*]");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["tags"] = values });
                rows.Query().Where(where).GetPlan()["index"]["mode"].AsString.Should().StartWith("INDEX SEEK(tags IN");
                return ThreadAllocation.Measure(() =>
                {
                    if (rows.Query().Where(where).ForUpdate().Count() != 1) throw new InvalidOperationException("wrong count");
                });
            });
        }
#endif
    }
}
