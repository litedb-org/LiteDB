using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Tests.Expressions;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// How many expressions a query compiles when only its values are new.
    /// </summary>
    public class QueryCompilation_Tests
    {
        public class Row
        {
            public int Id { get; set; }
            public int Key { get; set; }
            public string Name { get; set; }
            public Guid Token { get; set; }
            public int[] Tags { get; set; }
        }

        private static readonly Dictionary<string, Func<ILiteCollection<Row>, LiteDatabase, int, int>> Queries =
            new Dictionary<string, Func<ILiteCollection<Row>, LiteDatabase, int, int>>
            {
                ["Query.EQ"] = (rows, db, i) => rows.Find(Query.EQ("Key", i)).Count(),
                ["Query.Not"] = (rows, db, i) => rows.Find(Query.Not("Key", i)).Count(),
                ["Query.LT"] = (rows, db, i) => rows.Find(Query.LT("Key", i)).Count(),
                ["Query.LTE"] = (rows, db, i) => rows.Find(Query.LTE("Key", i)).Count(),
                ["Query.GT"] = (rows, db, i) => rows.Find(Query.GT("Key", i)).Count(),
                ["Query.GTE"] = (rows, db, i) => rows.Find(Query.GTE("Key", i)).Count(),
                ["Query.Between"] = (rows, db, i) => rows.Find(Query.Between("Key", i, i + 1)).Count(),
                ["Query.In"] = (rows, db, i) => rows.Find(Query.In("Key", i, i + 1)).Count(),
                ["Query.StartsWith"] = (rows, db, i) => rows.Find(Query.StartsWith("Name", "n" + i)).Count(),
                ["Query.Contains"] = (rows, db, i) => rows.Find(Query.Contains("Name", "n" + i)).Count(),
                ["Query.EQ guid"] = (rows, db, i) => rows.Find(Query.EQ("Token", Token(i))).Count(),
                ["Query.And"] = (rows, db, i) => rows.Find(Query.And(Query.GTE("Key", i), Query.LT("Key", i + 3))).Count(),
                ["Query.Or"] = (rows, db, i) => rows.Find(Query.Or(Query.EQ("Key", i), Query.EQ("Key", i + 3))).Count(),
                ["Query.Any"] = (rows, db, i) => rows.Find(Query.Any().EQ("Tags", i)).Count(),
                ["Find(string)"] = (rows, db, i) => rows.Find("Key = " + i).Count(),
                ["FindOne(string)"] = (rows, db, i) => rows.FindOne("Key = " + i).Key,
                ["SQL"] = (rows, db, i) => db.Execute("SELECT $ FROM rows WHERE Key = " + i).ToEnumerable().Count(),
                ["LINQ"] = (rows, db, i) => rows.Find(x => x.Key == i).Count(),
                ["Count"] = (rows, db, i) => rows.Count(Query.EQ("Key", i)),
                ["Exists"] = (rows, db, i) => rows.Exists(Query.EQ("Key", i)) ? 1 : 0,
                ["DeleteMany"] = (rows, db, i) => rows.DeleteMany(Query.EQ("Key", i)),
                ["DeleteMany by id"] = (rows, db, i) => rows.DeleteMany(Query.EQ("_id", i + 1)),
                ["UpdateMany"] = (rows, db, i) => rows.UpdateMany("{ Name: \"changed\" }", Query.EQ("Key", i)),
                ["UpdateMany literal"] = (rows, db, i) => rows.UpdateMany("{ Name: \"changed" + i + "\" }", Query.EQ("Key", i))
            };

        // Without an index, a comparison of a plain field with a number or a string is evaluated on the stored
        // document. These need the compiled predicate: the operator or the value is not supported there, or, for
        // LT, LTE and Not, enough matching documents in a row switch the scan to complete documents.
        private static readonly string[] CompiledWithoutIndex =
        {
            "Query.Not", "Query.LT", "Query.LTE", "Query.Between", "Query.In", "Query.StartsWith", "Query.Contains", "Query.EQ guid", "Query.Any"
        };

        public static IEnumerable<object[]> Names() => Queries.Keys.SelectMany(x => new[] { new object[] { x, true }, new object[] { x, false } });

        [Theory]
        [MemberData(nameof(Names))]
        public void New_values_compile_only_a_predicate_that_is_executed(string name, bool indexed)
        {
            ExpressionDeferral_Tests.EmptyCache();
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>("rows");
            // Compiled expressions are cached process-wide by their text, so no two cases may share a value.
            var first = 1000 * (1 + Array.IndexOf(Queries.Keys.ToArray(), name) * 2 + (indexed ? 1 : 0));
            rows.Insert(Enumerable.Range(first, 60).Select(i => new Row { Id = i + 1, Key = i, Name = "n" + i, Token = Token(i), Tags = new[] { i, i + 1 } }));

            if (indexed)
            {
                rows.EnsureIndex("Key");
                rows.EnsureIndex("Name");
                rows.EnsureIndex("Token");
                rows.EnsureIndex("tags", "$.Tags[*]");
            }

            var query = Queries[name];
            query(rows, db, first + 11).Should().BeGreaterThan(0);

            var expected = !indexed && CompiledWithoutIndex.Contains(name) ? 1 : 0;

            foreach (var i in new[] { first + 41, first + 43, first + 47 })
            {
                var count = 0;
                ExpressionDeferral_Tests.Compilations(() => count = query(rows, db, i)).Should().Be(expected, "value {0}", i);
                count.Should().BeGreaterThan(0);
            }
        }

        private static Guid Token(int i) => new Guid(i, 5, 7, new byte[8]);
    }
}
