using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A transaction that has written to a collection reads its own changes. While it reads a query it can also change
    /// documents that the query has not reached. That stopped the engine, or ended the query early without an error.
    /// </summary>
    public class ScanChangesAhead_Tests
    {
        private const int Count = 300;

        private static readonly Dictionary<string, Func<ILiteQueryable<BsonDocument>, ILiteQueryableResult<BsonDocument>>> Queries =
            new Dictionary<string, Func<ILiteQueryable<BsonDocument>, ILiteQueryableResult<BsonDocument>>>
        {
            ["all"] = x => x,
            ["primary key range"] = x => x.Where("_id >= 1"),
            ["primary key descending"] = x => x.Where("_id >= 1").OrderByDescending("_id"),
            ["index range"] = x => x.Where("rank >= 1"),
            ["index range descending"] = x => x.Where("rank >= 1").OrderByDescending("rank"),
            ["index"] = x => x.OrderBy("rank"),
            ["one key"] = x => x.Where("same = 7"),
            ["in"] = x => x.Where("same IN [7, 8]"),
            ["not equal"] = x => x.Where("same != 8"),
            ["starts with"] = x => x.Where("name LIKE 'n%'"),
            ["like"] = x => x.Where("name LIKE '%n%'"),
            ["several keys"] = x => x.Where("tags[*] ANY >= 0"),
            ["filter"] = x => x.Where("plain > 0"),
            ["key only"] = x => x.Select("{ _id }"),
            ["sort"] = x => x.OrderBy("plain"),
            ["sort by two"] = x => x.OrderBy("same + 1").ThenByDescending("plain"),
            ["sort, limited"] = x => x.OrderBy("plain").Limit(200),
            ["sort after include"] = x => x.Include("other").OrderBy("plain"),
            ["group"] = x => x.GroupBy("plain").Select("{ _id: @key, n: COUNT(*), m: MAX(*.plain) }")
        };

        public static IEnumerable<object[]> Cases() =>
            from query in Queries.Keys from change in new[] { "delete", "delete others", "delete all", "update", "replace" } select new object[] { query, change };

        [Theory]
        [MemberData(nameof(Cases))]
        public void A_query_goes_on_when_the_documents_ahead_of_it_change(string query, string change)
        {
            foreach (var handle in new[] { true, false })
            {
                using var file = new TempFile();
                using (var db = Create(file.Filename))
                {
                    ReadAndChange(db, query, change, handle);

                    // the engine still works, also outside of this collection
                    db.GetCollection("keep").Insert(new BsonDocument { ["_id"] = 1 });
                }

                using (var db = new LiteDatabase(file.Filename))
                {
                    db.GetCollection("keep").Count().Should().Be(1);
                    var rows = db.GetCollection("rows");
                    var stored = rows.FindAll().ToArray();
                    rows.Count("rank > -1000000").Should().Be(stored.Length);
                    rows.Find("rank > -1000000").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(stored.Select(x => x["_id"].AsInt32));
                }
            }
        }

        private static LiteDatabase Create(string filename)
        {
            var db = new LiteDatabase(filename);
            var rows = db.GetCollection("rows");
            foreach (var field in new[] { "rank", "same", "name" }) rows.EnsureIndex(field);
            rows.EnsureIndex("tags", "tags[*]");
            rows.EnsureIndex("code", true);
            rows.Insert(Enumerable.Range(1, Count).Select(id => Row(id)));
            return db;
        }

        private static BsonDocument Row(int id, int? rank = null) => new BsonDocument
        {
            ["_id"] = id, ["rank"] = rank ?? id, ["code"] = id, ["same"] = 7, ["name"] = "n" + id.ToString("0000"), ["plain"] = id,
            ["tags"] = new BsonArray { id, id + 1, id + 2 }, ["text"] = new string('x', 300)
        };

        private static void ReadAndChange(LiteDatabase db, string query, string change, bool handle)
        {
            using var transaction = handle ? db.BeginTransaction() : null;
            if (!handle) db.BeginTrans().Should().BeTrue();
            var rows = transaction?.GetCollection("rows") ?? db.GetCollection("rows");
            rows.Update(Row(Count)).Should().BeTrue();

            using var reader = Queries[query](rows.Query()).ExecuteReader();
            var untouched = new HashSet<int>(Enumerable.Range(1, Count));
            var returned = new List<int>();

            while (reader.Read())
            {
                var id = reader.Current["_id"].AsInt32;
                returned.Add(id);
                returned.Count.Should().BeLessThan(2 * Count, "the query must end");
                if (returned.Count > 100) continue;

                // direction of this query
                var step = returned.Count > 1 && returned[1] < returned[0] || query.Contains("descending") || query == "sort by two" ? -1 : 1;
                var others = change == "delete others" ? new[] { id + step, id + 2 * step, id - step } : new[] { id + step };

                if (change == "delete all")
                {
                    if (returned.Count != 5) continue;
                    rows.DeleteAll();
                    untouched.IntersectWith(returned);
                    continue;
                }

                foreach (var other in others.Where(x => x >= 1 && x <= Count))
                {
                    var known = untouched.Remove(other);
                    if (change.StartsWith("delete")) rows.Delete(other).Should().Be(known);
                    if (change == "update") rows.Update(Row(other, -other)).Should().BeTrue();
                    if (change == "replace")
                    {
                        // the new document can take the place of the old one in its page
                        rows.Delete(other).Should().Be(known);
                        rows.Insert(Row(1000 + returned.Count));
                    }
                }
            }

            // whoever was not changed is returned exactly once
            returned.Should().OnlyHaveUniqueItems();
            returned.Should().Contain(untouched.Where(x => x <= 200 || !query.Contains("limited")));
            // groups are those of the start of the loop
            if (query == "group") returned.Should().HaveCount(Count);
            else if (change.StartsWith("delete")) returned.Count.Should().BeLessThan(Count);

            reader.Dispose();
            if (handle) transaction.Commit(); else db.Commit().Should().BeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Duplicates_can_be_removed_while_reading_the_collection(bool shared)
        {
            using var file = new TempFile();
            var connection = $"Filename={file.Filename};Connection={(shared ? "shared" : "direct")}";
            using var db = new LiteDatabase(connection);
            using var peer = new LiteDatabase(connection);
            db.GetCollection("people").Insert(Enumerable.Range(1, 100).Select(i => new BsonDocument { ["_id"] = i, ["name"] = "n" + i / 2 }));

            using (var transaction = db.BeginTransaction())
            {
                var people = transaction.GetCollection("people");
                people.Update(new BsonDocument { ["_id"] = 50, ["name"] = "changed" }).Should().BeTrue();

                foreach (var person in people.FindAll())
                {
                    people.DeleteMany("name = @0 AND _id > @1", person["name"], person["_id"]);
                }

                transaction.Commit();
            }

            peer.GetCollection("people").FindAll().Select(x => x["name"].AsString).Should().OnlyHaveUniqueItems().And.HaveCount(52);
        }

        [Fact]
        public void An_update_can_read_its_documents_from_a_query_of_the_same_collection()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("rank");
            rows.Insert(Enumerable.Range(1, 100).Select(i => new BsonDocument { ["_id"] = i, ["rank"] = i }));

            db.BeginTrans();
            rows.Update(new BsonDocument { ["_id"] = 100, ["rank"] = 100 });
            rows.Update(rows.Find("rank > 0 AND rank < 90").Where(x => x["_id"] % 10 == 0)
                .Select(x => new BsonDocument { ["_id"] = x["_id"].AsInt32 + 1, ["rank"] = -1 })).Should().Be(8);
            db.Commit();

            rows.Count("rank = -1").Should().Be(8);
        }

        [Theory]
        [InlineData("SELECT { rank } FROM rows WHERE rank >= 1 ORDER BY rank % 7", "drop")]
        [InlineData("SELECT { rank } FROM rows WHERE rank >= 1 ORDER BY rank % 7", "update")]
        [InlineData("SELECT { rank, x } FROM rows WHERE rank >= 1 ORDER BY rank % 7", "update")]
        [InlineData("SELECT { rank: @key } FROM rows GROUP BY rank", "update")]
        public void A_sorted_result_keeps_the_documents_whose_index_nodes_are_gone(string query, string change)
        {
            using var file = new TempFile();
            using var db = Create(file.Filename);
            db.BeginTrans();
            db.GetCollection("rows").Update(Row(1));
            var count = 0;

            using (var reader = db.Execute(query))
            {
                while (reader.Read())
                {
                    if (count++ > 0) continue;
                    if (change == "drop") db.GetCollection("rows").DropIndex("rank").Should().BeTrue();
                    else db.GetCollection("rows").UpdateMany("{ rank: rank + 100000 }", "rank % 3 = 0").Should().BeGreaterThan(0);
                }
            }

            count.Should().Be(Count);
            db.Commit().Should().BeTrue();
        }

        [Theory]
        [InlineData(50)]
        [InlineData(400)]
        public void Every_step_can_move_all_documents_ahead(int count)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("rank");
            rows.Insert(Enumerable.Range(1, count).Select(i => new BsonDocument { ["_id"] = i, ["rank"] = i }));

            db.BeginTrans();
            rows.Update(new BsonDocument { ["_id"] = 1, ["rank"] = 1 });
            rows.Query().OrderBy("rank").ToEnumerable()
                .Select(x => { rows.UpdateMany("{ rank: rank + 100000 }", "rank >= 0"); return x["_id"].AsInt32; })
                .Should().BeEquivalentTo(Enumerable.Range(1, count));
            db.Commit().Should().BeTrue();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("rank >= 1")]
        [InlineData("rank != 7")]
        [InlineData("rank IN [1, 2, 3, 1000]")]
        public void A_collection_can_be_copied_into_itself(string filter)
        {
            using var file = new TempFile();
            using var db = Create(file.Filename);
            var rows = db.GetCollection("rows");
            var expected = filter == null ? Count : rows.Count(filter);
            var id = 1000000;

            rows.Insert((filter == null ? rows.FindAll() : rows.Find(filter)).Select(x =>
            {
                x["code"] = x["_id"] = ++id;
                return x;
            }).Take(10 * Count)).Should().Be(expected);

            rows.Count().Should().Be(Count + expected);
        }

        [Theory]
        [InlineData("SELECT $ FROM rows WHERE rank >= 1", Count)]
        [InlineData("SELECT $ FROM rows WHERE code IN [1, 2, 3, 4, 5]", 5)]
        public void A_query_goes_on_when_its_index_is_dropped(string query, int expected)
        {
            using var file = new TempFile();
            using var db = Create(file.Filename);
            db.BeginTrans();
            db.GetCollection("rows").Update(Row(1));

            using (var reader = db.Execute(query))
            {
                reader.Read().Should().BeTrue();
                db.GetCollection("rows").DropIndex(query.Contains("code") ? "code" : "rank").Should().BeTrue();
                var rows = 1;
                while (reader.Read()) rows++;
                rows.Should().Be(expected);
            }

            db.Commit().Should().BeTrue();
            db.GetCollection("rows").Count().Should().Be(Count);
        }
    }
}
