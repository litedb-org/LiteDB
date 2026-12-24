using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// A descending LIKE prefix query over an index with an ordinal collation returned ascending order, and
    /// nothing when no key was equal to the prefix.
    /// </summary>
    public class LikePrefixOrder_Tests
    {
        [Theory]
        [InlineData("/Ordinal")]
        [InlineData("/OrdinalIgnoreCase")]
        [InlineData("en-US/IgnoreCase")]
        public void Descending_prefix_query_returns_descending_order(string collation)
        {
            using var db = Open(collation);
            var rows = Fill(db, new BsonValue[] { "a", "ab", "ab1", "abc", "ac1", "b", "0" });

            Words(rows, "a%", Query.Descending).Should().Equal("ac1", "abc", "ab1", "ab", "a");
            Words(rows, "a%", Query.Ascending).Should().Equal("a", "ab", "ab1", "abc", "ac1");
            Words(rows, "a%1", Query.Descending).Should().Equal("ac1", "ab1");
            rows.Query().Where("$.word LIKE 'a%'").OrderByDescending("$.word").Offset(1).Limit(2).ToArray()
                .Select(x => x["word"].AsString).Should().Equal("abc", "ab1");
        }

        [Theory]
        [InlineData("/Ordinal")]
        [InlineData("/OrdinalIgnoreCase")]
        [InlineData("en-US/IgnoreCase")]
        public void Descending_prefix_query_finds_keys_when_none_equals_the_prefix(string collation)
        {
            using var db = Open(collation);
            var rows = Fill(db, new BsonValue[] { "ab", "ac", "b", "0" });

            Words(rows, "a%", Query.Descending).Should().Equal("ac", "ab");
            Words(rows, "c%", Query.Descending).Should().BeEmpty();
        }

        // Keys around the end of a prefix range: the last characters, surrogate pairs, neighbours of letters in both
        // cases, repeated keys, other types. A text cannot store half a pair, but a pattern can end with one.
        private static readonly BsonValue[] _keys =
        {
            "", "a", "a", "A", "ab", "aB", "AB", "a\uffff", "a\uffff\uffff", "a\uffffb", "\uffff", "\uffff\uffff", "b", "B", "Z", "z", "[", "`", "{",
            "a\ue000", "a\U0001F600", "a\U0001F600b", "a\U0010FFFF", "\U0001F600", "\U0001F601", "\U00010400", "\U00010428", "\U00010428b", "\u0100", "\u0101b", "\u00ff",
            BsonValue.Null, 1, true, new BsonArray("a"), new BsonDocument { ["a"] = 1 }
        };

        private static readonly string[] _patterns =
        {
            "%", "", "%b", "_", "_%", "a", "a%", "A%", "a_", "a_%", "a%b", "a%_", "_b%", "aa%", "Z%", "z%", "[%", "a\uffff%", "a\uffff_", "\uffff%", "\uffff\uffff%",
            "a\ud83d%", "a\ud83d_", "a\ud83d_%", "\ud83d%", "\ud83d", "\ud801%", "\udbff%", "\U0001F600%", "\U00010400%", "\U00010428%", "\u0100%", "\u0101%", "\u00fe%"
        };

        public static IEnumerable<object[]> Collations() =>
            new[] { "/Ordinal", "/OrdinalIgnoreCase", "tr-TR/OrdinalIgnoreCase", "/None", "en-US/IgnoreCase" }.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(Collations))]
        public void Prefix_queries_equal_a_sorted_scan_without_index(string collation)
        {
            using var db = Open(collation);
            var rows = Fill(db, _keys);
            var order = new Collation(collation);

            foreach (var pattern in _patterns)
            {
                var like = BsonExpression.Create("$.word LIKE @0", new BsonValue(pattern));
                var matches = _keys.Where(x => x.IsString && like.ExecuteScalar(new BsonDocument { ["word"] = x }, order).AsBoolean).ToArray();
                var because = "pattern " + JsonSerializer.Serialize(pattern);

                foreach (var direction in new[] { Query.Ascending, Query.Descending })
                {
                    var found = rows.Query().Where(like).OrderBy("$.word", direction).ToArray().Select(x => x["word"]).ToArray();

                    // equal keys have no fixed order, so compare the texts as a set and the order by the collation
                    found.Select(x => x.AsString).OrderBy(x => x, System.StringComparer.Ordinal).Should()
                        .Equal(matches.Select(x => x.AsString).OrderBy(x => x, System.StringComparer.Ordinal), because);
                    found.Zip(found.Skip(1), (x, y) => order.Compare(x, y) * direction).Should().NotContain(1, because);
                }

                // the same keys as array items, where the scan steps over the document it returned
                var items = db.GetCollection("items");
                db.BeginTrans();
                items.Query().Where(BsonExpression.Create("$.words[*] ANY LIKE @0", new BsonValue(pattern))).OrderByDescending("$.words[*]").ForUpdate()
                    .ToEnumerable().Count(x => items.Update(x)).Should().Be(matches.Length, because);
                db.Commit();
            }
        }

        private static LiteDatabase Open(string collation) =>
            new LiteDatabase(new ConnectionString { Filename = ":memory:", Collation = new Collation(collation) });

        private static ILiteCollection<BsonDocument> Fill(LiteDatabase db, BsonValue[] keys)
        {
            var rows = db.GetCollection("rows");
            var items = db.GetCollection("items");
            rows.EnsureIndex("word", "$.word");
            items.EnsureIndex("words", "$.words[*]");
            rows.Insert(keys.Select((x, i) => new BsonDocument { ["_id"] = i + 1, ["word"] = x }));
            items.Insert(keys.Select((x, i) => new BsonDocument { ["_id"] = i + 1, ["words"] = new BsonArray(x, 7) }));
            return rows;
        }

        private static IEnumerable<string> Words(ILiteCollection<BsonDocument> rows, string pattern, int order)
        {
            var query = rows.Query().Where($"$.word LIKE '{pattern}'").OrderBy("$.word", order);
            query.GetPlan()["index"]["name"].AsString.Should().Be("word");
            return query.ToArray().Select(x => x["word"].AsString);
        }
    }
}
