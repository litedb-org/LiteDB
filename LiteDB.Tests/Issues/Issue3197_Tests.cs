using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A document has one index entry per array item. Deleting or updating the document that an index
    /// scan just returned removes all of them, so the scan must not continue from one of them.
    /// </summary>
    public class Issue3197_Tests
    {
        public enum Change
        {
            DeleteMany, UpdateMany, SqlDelete, SqlUpdate,
            DeleteLoop, DeleteLoopDescending, UpdateLoop, UpdateLoopDescending
        }

        [Theory]
        [InlineData("$.tags[*] ANY <= 5", false)]
        [InlineData("$.tags[*] ANY <= 5", true)]
        [InlineData("$.tags[*] ANY >= 0", false)]
        [InlineData("$.tags[*] ANY IN [1, 2, 3]", false)]
        [InlineData("$.tags[*] ANY = 2", false)]
        [InlineData("$.tags[*] ANY != 2", false)]
        public void Delete_by_array_items_deletes_every_match(string where, bool transaction)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("tags", "$.tags[*]");
            rows.Insert(Enumerable.Range(1, 45).Select(i => new BsonDocument { ["_id"] = i, ["tags"] = new BsonArray(i % 4, (i + 1) % 4) }));
            var matches = rows.Count(where);

            if (transaction) db.BeginTrans();
            rows.DeleteMany(where).Should().Be(matches);
            if (transaction) db.Commit();

            rows.Count().Should().Be(45 - matches);
            rows.Count(where).Should().Be(0);
        }

        // The freed entries are reused for the new keys: the scan jumped to the end and reported 1 of 20.
        [Theory]
        [InlineData("$.tags[*] ANY >= 0", 20)]
        [InlineData("$.tags[*] ANY <= 60", 20)]
        [InlineData("$.tags[*] ANY != 77", 20)]
        [InlineData("$.tags[*] ANY BETWEEN 2 AND 9", 4)]
        public void Update_of_array_items_skips_no_match(string where, int matches)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("tags", "$.tags[*]");
            rows.Insert(Enumerable.Range(1, 20).Select(i => new BsonDocument { ["_id"] = i, ["tags"] = new BsonArray(2 * i, 2 * i + 1), ["changes"] = 0 }));

            rows.UpdateMany("{ tags: ARRAY(MAP($.tags[*] => @ + 100)), changes: $.changes + 1 }", where).Should().Be(matches);

            rows.FindAll().Select(x => x["changes"].AsInt32).Should().Equal(Enumerable.Range(1, 20).Select(i => i <= matches ? 1 : 0));
        }

        // Under an ordinal collation the scan started at the prefix and walked away from the longer keys.
        [Theory]
        [InlineData("/Ordinal", true)]
        [InlineData("/Ordinal", false)]
        [InlineData("/OrdinalIgnoreCase", true)]
        [InlineData("/OrdinalIgnoreCase", false)]
        public void Descending_prefix_scan_of_array_items_changes_every_match(string collation, bool loop)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = ":memory:", Collation = new Collation(collation) });
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("words", "$.words[*]");
            rows.Insert(new[] { "a", "ab", "ab1", "abc", "ac1", "b", "0" }.Select((x, i) => new BsonDocument { ["_id"] = i + 1, ["words"] = new BsonArray(x, "x" + x) }));
            var returned = new List<int>();
            BsonDocument Change(BsonDocument row)
            {
                returned.Add(row["_id"].AsInt32);
                row["words"] = new BsonArray("zz");
                return row;
            }

            var query = rows.Query().Where("$.words[*] ANY LIKE 'a%'").OrderByDescending("$.words[*]");
            db.BeginTrans();
            if (loop) foreach (var row in query.ForUpdate().ToEnumerable()) rows.Update(Change(row)).Should().BeTrue();
            else rows.Update(query.ToEnumerable().Select(Change)).Should().Be(5);
            db.Commit();

            returned.Should().Equal(5, 4, 3, 2, 1);
            rows.Count("$.words[*] ANY = 'zz'").Should().Be(5);
            rows.Count("$.words[*] ANY LIKE 'a%'").Should().Be(0);
        }

#if NET8_0_OR_GREATER
        [Fact]
        public void Only_changing_scans_of_multikey_indexes_read_the_following_entry()
        {
            const int documents = 10000;
            const long entry = 100 * documents; // per document an address set allocates about 72 bytes, reading one more entry at least 140
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("multi", "$.multi[*]");
            rows.EnsureIndex("scalar", "$.scalar");
            rows.EnsureIndex("unique", "$.unique", true);
            rows.Insert(Enumerable.Range(1, documents).Select(i => new BsonDocument { ["_id"] = i, ["scalar"] = i, ["unique"] = i, ["multi"] = new BsonArray(i) }));

            var predicates = new[] { "$.multi[*] ANY >= 1", "$.scalar >= 1", "$.unique >= 1", "$._id >= 1" };
            var read = predicates.Select(Scan).ToArray();
            db.BeginTrans();
            rows.Update(rows.FindById(1)); // the scans below get this write snapshot
            var write = predicates.Select(Scan).ToArray();
            db.Rollback();

            read[0].Should().BeLessThan(read[1] + entry, "a read snapshot does not change");
            write[0].Should().BeGreaterThan(read[0] + entry);
            for (var i = 1; i < predicates.Length; i++) write[i].Should().BeLessThan(read[i] + entry, predicates[i] + " finds one entry per document");

            // the first runs warm the page cache and the compiled expressions
            long Scan(string predicate) => Enumerable.Range(0, 4).Min(_ => ThreadAllocation.Measure(() =>
            {
                if (rows.Query().Where(predicate).Count() != documents) throw new InvalidOperationException("wrong count");
            }));
        }
#endif

        // query, index the planner must use, expression of that index
        private static readonly Dictionary<string, (string Where, string Index, string Expression)> _queries = new Dictionary<string, (string, string, string)>
        {
            ["equal"] = ("$.tags[*] ANY = 3", "tags", "$.tags[*]"),
            ["less"] = ("$.tags[*] ANY < 4", "tags", "$.tags[*]"),
            ["less-or-equal"] = ("$.tags[*] ANY <= 4", "tags", "$.tags[*]"),
            ["greater"] = ("$.tags[*] ANY > 4", "tags", "$.tags[*]"),
            ["greater-or-equal"] = ("$.tags[*] ANY >= 4", "tags", "$.tags[*]"),
            ["between"] = ("$.tags[*] ANY BETWEEN 2 AND 5", "tags", "$.tags[*]"),
            ["in"] = ("$.tags[*] ANY IN [7, 2, 3, 2]", "tags", "$.tags[*]"),
            ["not-equal"] = ("$.tags[*] ANY != 3", "tags", "$.tags[*]"),
            ["second-filter"] = ("$.tags[*] ANY <= 6 AND $.group <= 4", "tags", "$.tags[*]"),
            ["nested"] = ("$.items[*].value ANY >= 2", "value", "$.items[*].value"),
            ["nested-array"] = ("$.items[*].sub[*] ANY <= 5", "sub", "$.items[*].sub[*]"),
            ["computed"] = ("MAP($.tags[*] => @ % 3) ANY <= 1", "rest", "MAP($.tags[*] => @ % 3)"),
            ["like-prefix"] = ("$.words[*] ANY LIKE 'a%'", "words", "$.words[*]"),
            ["like-prefix-suffix"] = ("$.words[*] ANY LIKE 'a%1'", "words", "$.words[*]"),
            ["like-suffix"] = ("$.words[*] ANY LIKE '%1'", "words", "$.words[*]"),
            ["like-exact"] = ("$.words[*] ANY LIKE 'ax'", "words", "$.words[*]"),
            ["word"] = ("$.words[*] ANY = 'ax'", "words", "$.words[*]"),
        };

        public static IEnumerable<object[]> Changes() =>
            from query in _queries.Keys
            from change in Enum.GetValues(typeof(Change)).Cast<Change>()
            where query == "less" || query == "word" || (change != Change.SqlDelete && change != Change.SqlUpdate) // these call the same methods
            select new object[] { query, change };

        [Theory]
        [MemberData(nameof(Changes))]
        public void Changes_equal_those_of_a_scan_without_index(string query, Change change)
        {
            var collations = new[] { "/Ordinal", "/OrdinalIgnoreCase", "en-US/None", "/IgnoreCase", "en-US/IgnoreCase" };

            for (var seed = 1; seed <= 6; seed++)
            {
                // a limit of one page writes the pages out whenever the scan continues
                var settings = new ConnectionString { Filename = ":memory:", Collation = new Collation(collations[seed % 5]) };
                if (seed % 2 == 0) settings.TransactionPageLimit = 1;

                using var db = new LiteDatabase(settings);
                // with few documents, neighbouring entries often belong to the same one
                CompareWithScan(db, query, change, seed, documents: seed * 2, keys: 9, padding: 100);
            }
        }

        [Theory]
        [InlineData(ConnectionType.Direct, Change.DeleteMany)]
        [InlineData(ConnectionType.Direct, Change.UpdateMany)]
        [InlineData(ConnectionType.Direct, Change.UpdateLoopDescending)]
        [InlineData(ConnectionType.Shared, Change.DeleteMany)]
        [InlineData(ConnectionType.Shared, Change.UpdateMany)]
        public void Transaction_that_writes_pages_out_changes_every_match(ConnectionType connection, Change change)
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file.Filename, Connection = connection, TransactionPageLimit = 50 };

            using (var db = new LiteDatabase(settings)) CompareWithScan(db, "greater-or-equal", change, seed: 5, documents: 300, keys: 1000, padding: 4000);

            using var reopened = new LiteDatabase(settings);
            AssertEqualCollections(reopened.GetCollection("indexed"), reopened.GetCollection("plain"), "reopened");
        }

        private static void CompareWithScan(LiteDatabase db, string query, Change change, int seed, int documents, int keys, int padding)
        {
            var (where, name, expression) = _queries[query];
            var random = new Random(seed);
            var indexed = db.GetCollection("indexed");
            var plain = db.GetCollection("plain");
            var rows = Enumerable.Range(1, documents).Select(i => Document(random, i, keys, padding)).ToArray();

            foreach (var index in _queries.Values.SelectPlain(x => (x.Index, x.Expression)).Distinct()) indexed.EnsureIndex(index.Index, index.Expression);
            indexed.EnsureIndex("code", "$.code", true);
            indexed.EnsureIndex("group", "$.group");
            indexed.Insert(rows);
            plain.Insert(rows);

            indexed.Query().Where(where).GetPlan()["index"]["name"].AsString.Should().Be(name);
            var because = $"seed {seed}";
            var matches = plain.Count(where);

            Apply(db, plain, where, null, change, documents).Should().Be(matches, because);
            Apply(db, indexed, where, expression, change, documents).Should().Be(matches, because);

            AssertEqualCollections(indexed, plain, because);
        }

        private static int Apply(LiteDatabase db, ILiteCollection<BsonDocument> rows, string where, string order, Change change, int limit)
        {
            // moves the array items past the scan and lets the document grow
            const string update = "{ tags: ARRAY(MAP($.tags[*] => @ + 20)), words: ARRAY(MAP($.words[*] => @ + 'x')), " +
                "items: [{ value: $.group, sub: [2, 2, 7] }], code: $.code + 1000, group: $.group + 1, pad: $.pad + $.pad, changes: $.changes + 1 }";

            switch (change)
            {
                case Change.DeleteMany: return rows.DeleteMany(where);
                case Change.UpdateMany: return rows.UpdateMany(update, where);
                case Change.SqlDelete: return db.Execute($"DELETE {rows.Name} WHERE {where}").Current.AsInt32;
                case Change.SqlUpdate: return db.Execute($"UPDATE {rows.Name} SET {update} WHERE {where}").Current.AsInt32;
            }

            var query = rows.Query().Where(where);
            var descending = change == Change.DeleteLoopDescending || change == Change.UpdateLoopDescending;
            if (order != null) query = descending ? query.OrderByDescending(order) : query.OrderBy(order);
            var count = 0;

            db.BeginTrans().Should().BeTrue();
            foreach (var row in query.ForUpdate().ToEnumerable())
            {
                if (++count > limit) throw new InvalidOperationException("the scan does not end");

                if (change == Change.DeleteLoop || change == Change.DeleteLoopDescending)
                {
                    rows.Delete(row["_id"]).Should().BeTrue();
                    continue;
                }

                var step = descending ? -20 : 20;
                row["tags"] = new BsonArray(row["tags"].AsArray.Select(x => new BsonValue(x.AsInt32 + step)));
                row["words"] = new BsonArray(row["words"].AsArray.Select(x => new BsonValue(x.AsString + "1")));
                row["items"] = new BsonArray();
                row["changes"] = row["changes"].AsInt32 + 1;
                rows.Update(row).Should().BeTrue();
            }
            db.Commit().Should().BeTrue();
            return count;
        }

        private static BsonDocument Document(Random random, int id, int keys, int padding)
        {
            // up to four items: empty arrays, repeated items and words that differ only in case
            BsonArray Items(Func<BsonValue> item) => new BsonArray(Enumerable.Range(0, random.Next(5)).Select(_ => item()).ToArray());
            BsonValue Number() => new BsonValue(random.Next(keys));
            BsonValue Word() => new BsonValue(new[] { "ax", "AX", "a", "Ay1", "ay1", "bx", "b1", "B" }[random.Next(8)]);

            return new BsonDocument
            {
                ["_id"] = id, ["code"] = id, ["group"] = random.Next(9), ["changes"] = 0,
                ["tags"] = Items(Number), ["words"] = Items(Word),
                ["items"] = Items(() => new BsonDocument { ["value"] = Number(), ["sub"] = Items(Number) }),
                ["pad"] = new string('p', random.Next(padding))
            };
        }

        private static void AssertEqualCollections(ILiteCollection<BsonDocument> indexed, ILiteCollection<BsonDocument> plain, string because)
        {
            Text(indexed.FindAll()).Should().Equal(Text(plain.FindAll()), because);

            // every index holds the keys of the stored documents and no others
            var numbers = new[] { -20, -13, 0, 1, 2, 3, 7, 8, 20, 21, 23, 28 }.Select(i => "ANY = " + i).Concat(new[] { "ANY >= -100", "ANY != 1" }).ToArray();
            var words = new[] { "ANY LIKE '%'", "ANY >= ''", "ANY = 'ax'", "ANY = 'AX1'", "ANY = 'axx'", "ANY = 'b'" };

            foreach (var (_, _, expression) in _queries.Values.Distinct().GroupBy(x => x.Expression).SelectPlain(x => x.First()))
            {
                foreach (var predicate in expression == "$.words[*]" ? words : numbers)
                {
                    var where = expression + " " + predicate;
                    Text(indexed.Find(where)).Should().Equal(Text(plain.Find(where)), because + ", " + where);
                }
            }

            foreach (var field in new[] { "$.code", "$.group" })
            {
                indexed.Query().OrderBy(field).ToArray().Select(x => x[field.Substring(2)].AsInt32)
                    .Should().Equal(plain.FindAll().Select(x => x[field.Substring(2)].AsInt32).OrderBy(x => x), because);
            }
        }

        private static string[] Text(IEnumerable<BsonDocument> rows) => rows.OrderBy(x => x["_id"].AsInt32).Select(x => JsonSerializer.Serialize(x)).ToArray();
    }
}
