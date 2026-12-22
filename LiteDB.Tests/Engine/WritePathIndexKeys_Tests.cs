using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The keys a write stores must be those of the enumerable path: Execute followed by Distinct.
    /// </summary>
    public class WritePathIndexKeys_Tests
    {
        private static readonly string[] Expressions =
        {
            // one value for every document, including null and an array as a single key
            "$.Num", "$.Missing", "$.Sub.Name", "$.Sub.Missing.Deeper", "$.List", "$.List[0]", "$.List[-1]", "$.List[99]",
            "LOWER($.Text)", "$.Num + 1", "$.Num > 3", "$.Num > 3 AND $.Flag = true", "$.Num = 1 OR $.Flag = false",
            "$.List[*] ANY = 2", "COUNT($.List)", "ARRAY($.List[*])", "JOIN($.List[*])", "SUM($.List[*])",
            "IIF($.Flag = true, $.Num, $.Text)", "{ a: $.Num, b: $.Text }", "[$.Num, $.Text]", "$.Num / 2", "$._id + 1",
            "UPPER($.Num)", "SUBSTRING($.Text, 0)", "$.Num BETWEEN 1 AND 5", "$.Num IN [1, 2]",
            // any number of values: none, one, several, duplicates
            "$.List[*]", "$.Missing[*]", "$.Num[*]", "$.Text[*]", "$.List[@ > 1]", "$.Items[*].Name", "$.Items[@.Name = 'x'].Name",
            "ITEMS($.List)", "UNION($.List[*], $.List[*])", "EXCEPT($.List[*], $.List[*])", "DISTINCT($.List[*])",
            "MAP($.List[*] => @ + 1)", "FILTER($.List[*] => @ > 100)", "SORT($.List[*] => @)", "SPLIT($.Text, ',')",
            "IIF($.Flag = true, $.List[*], $.Items[*].Name)", "KEYS($.Sub)", "VALUES($.Sub)", "CONCAT($.List[*], $.Num)"
        };

        private static BsonDocument[] Documents()
        {
            return new[]
            {
                new BsonDocument
                {
                    ["_id"] = 1, ["Num"] = 1, ["Text"] = "b,A,a", ["Flag"] = true, ["List"] = new BsonArray { 3, 1, 3, 2, 1 },
                    ["Sub"] = new BsonDocument { ["Name"] = "n", ["Again"] = "n" },
                    ["Items"] = new BsonArray { new BsonDocument { ["Name"] = "x" }, new BsonDocument { ["Name"] = "X" }, new BsonDocument() }
                },
                new BsonDocument { ["_id"] = 2 },
                new BsonDocument { ["_id"] = 3, ["Num"] = 4.0, ["Text"] = "", ["Flag"] = false, ["List"] = new BsonArray() },
                new BsonDocument
                {
                    // equal numbers of different types are one key; the first one is stored
                    ["_id"] = 4, ["Num"] = 7L, ["Text"] = "Z", ["List"] = new BsonArray { 2, 2.0, 2L, 2m, BsonValue.Null, BsonValue.Null, "2" }
                },
                new BsonDocument
                {
                    ["_id"] = 5, ["Num"] = BsonValue.Null, ["Text"] = 12, ["Flag"] = "true", ["List"] = "not a list",
                    ["Sub"] = 1, ["Items"] = new BsonArray { 1, BsonValue.Null }
                },
                new BsonDocument
                {
                    ["_id"] = 6, ["Num"] = new BsonArray { 1, 1 }, ["Text"] = "same", ["Flag"] = true,
                    ["List"] = new BsonArray { new BsonArray { 1 }, new BsonArray { 1 }, new BsonDocument { ["a"] = 1 }, new BsonDocument { ["A"] = 1 } }
                },
                new BsonDocument { ["_id"] = 7, ["Num"] = 123456789012345.5m, ["Text"] = "SAME", ["List"] = new BsonArray { "a", "A", "b" } }
            };
        }

        public static IEnumerable<object[]> Collations() => new[]
        {
            new object[] { "" }, new object[] { "en-US/None" }, new object[] { "en-US/IgnoreCase" }
        };

        [Theory]
        [MemberData(nameof(Collations))]
        public void Stored_index_nodes_are_the_distinct_values_of_the_expression(string collationName)
        {
            var collation = collationName.Length == 0 ? Collation.Binary : new Collation(collationName);
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), Collation = collation });
            var documents = Documents();
            var indexes = CreateIndexes(engine);
            indexes.Count(x => x.Value.IsScalar).Should().BeGreaterThan(20);
            indexes.Count(x => !x.Value.IsScalar).Should().BeGreaterThan(12);

            engine.Insert("docs", documents, BsonAutoId.Int32).Should().Be(documents.Length);
            foreach (var document in documents)
            {
                // Insert order is index by index, key by key.
                StoredKeys(engine, document["_id"]).Should().Equal(ExpectedKeys(indexes, document, collation));
            }

            // Every document takes the content of every other one, so each kind of change happens.
            for (var shift = 1; shift < documents.Length; shift++)
            {
                var rotated = documents.Select((document, i) =>
                {
                    var next = new BsonDocument(documents[(i + shift) % documents.Length]);
                    next["_id"] = document["_id"];
                    return next;
                }).ToArray();

                engine.Update("docs", rotated).Should().Be(documents.Length);
                foreach (var document in rotated)
                {
                    // An update keeps nodes whose key is still used, so their order and number type can be older.
                    StoredKeys(engine, document["_id"]).Select(Loose).OrderBy(x => x, StringComparer.Ordinal)
                        .Should().Equal(ExpectedKeys(indexes, document, collation).Select(Loose).OrderBy(x => x, StringComparer.Ordinal));
                }
            }
        }

        [Fact]
        public void A_single_value_key_that_compares_strings_uses_the_collation_of_the_database()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), Collation = new Collation("en-US/IgnoreCase") });
            engine.EnsureIndex("docs", "Same", "$.Text = 'SAME'", false);
            BsonDocument Row(int id, string text) => new BsonDocument { ["_id"] = id, ["Text"] = text };

            engine.Insert("docs", new[] { Row(1, "same"), Row(2, "other") }, BsonAutoId.Int32);
            StoredKeys(engine, 1).Should().Equal(Text(1, true));
            StoredKeys(engine, 2).Should().Equal(Text(1, false));

            engine.Update("docs", new[] { Row(1, "other"), Row(2, "Same") }).Should().Be(2);
            StoredKeys(engine, 1).Should().Equal(Text(1, false));
            StoredKeys(engine, 2).Should().Equal(Text(1, true));
        }

        [Theory]
        [InlineData("$.Key")]
        [InlineData("LOWER($.Key)")]
        [InlineData("$.Sub.Key")]
        public void A_unique_violation_reports_the_same_key_and_leaves_nothing_behind(string expression)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.EnsureIndex("docs", "Other", "$.Other[*]", false);
            engine.EnsureIndex("docs", "Key", expression, true);
            engine.EnsureIndex("docs", "Last", "$.Last", false);

            BsonDocument Row(int id, BsonValue key) => new BsonDocument
            {
                ["_id"] = id, ["Key"] = key, ["Sub"] = new BsonDocument { ["Key"] = key }, ["Other"] = new BsonArray { id, id, 0 }, ["Last"] = id
            };

            var index = BsonExpression.Create(expression);
            engine.Insert("docs", new[] { Row(1, "a"), Row(2, BsonValue.Null) }, BsonAutoId.Int32);
            var before = new[] { 1, 2 }.Select(id => StoredKeys(engine, id)).ToArray();

            foreach (var key in new BsonValue[] { "a", BsonValue.Null })
            {
                var duplicate = LiteException.IndexDuplicateKey("Key", index.ExecuteScalar(Row(3, key))).Message;

                Action insert = () => engine.Insert("docs", new[] { Row(4, "free"), Row(3, key) }, BsonAutoId.Int32);
                insert.Should().Throw<LiteException>().WithMessage(duplicate);

                Action update = () => engine.Update("docs", new[] { Row(key.IsNull ? 1 : 2, key) });
                update.Should().Throw<LiteException>().WithMessage(duplicate);
            }

            for (var id = 1; id <= 2; id++) StoredKeys(engine, id).Should().Equal(before[id - 1]);
            StoredKeys(engine, 3).Should().BeNull();
            StoredKeys(engine, 4).Should().BeNull();
        }

        [Fact]
        public void An_expression_that_throws_fails_the_write_and_leaves_nothing_behind()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.EnsureIndex("docs", "First", "$.Num", false);
            engine.EnsureIndex("docs", "Ratio", "$.Num / $.By", false);
            BsonDocument Row(int id, decimal by) => new BsonDocument { ["_id"] = id, ["Num"] = 6m, ["By"] = by };
            engine.Insert("docs", new[] { Row(1, 2) }, BsonAutoId.Int32);

            Action insert = () => engine.Insert("docs", new[] { Row(2, 3), Row(3, 0) }, BsonAutoId.Int32);
            insert.Should().Throw<DivideByZeroException>();
            Action update = () => engine.Update("docs", new[] { Row(1, 0) });
            update.Should().Throw<DivideByZeroException>();

            StoredKeys(engine, 1).Should().Equal(Text(1, 6m), Text(2, 3m));
            StoredKeys(engine, 2).Should().BeNull();
            StoredKeys(engine, 3).Should().BeNull();
        }

        [Fact]
        public void A_vector_index_beside_single_and_multi_key_indexes_gets_no_ordinary_nodes()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("docs");
                rows.EnsureIndex("Num", "$.Num");
                rows.EnsureIndex("Embedding", "$.Embedding", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
                rows.EnsureIndex("List", "$.List[*]");
                rows.Insert(Enumerable.Range(1, 20).Select(Row));
                rows.Update(Enumerable.Range(1, 20).Where(id => id % 2 == 0).Select(id => RowOf(id + 100, id))).Should().Be(10);
                Check(rows);
            }
            using (var engine = new LiteEngine(file.Filename))
            {
                StoredKeys(engine, 1).Should().Equal(Text(1, 1), Text(3, 1), Text(3, 2));
                StoredKeys(engine, 2).Should().Equal(Text(1, 102), Text(3, 102), Text(3, 103));
            }
            using var reopened = new LiteDatabase(file.Filename);
            Check(reopened.GetCollection("docs"));

            static BsonDocument Row(int id) => RowOf(id, id);
            static BsonDocument RowOf(int value, int id) => new BsonDocument
            {
                ["_id"] = id, ["Num"] = value, ["List"] = new BsonArray { value, value + 1, value }, ["Embedding"] = new BsonVector(new[] { (float)value, 0f })
            };
            static void Check(ILiteCollection<BsonDocument> rows)
            {
                rows.Query().TopKNear("$.Embedding", new[] { 1f, 0f }, 1).ToArray().Select(x => x["_id"].AsInt32).Should().Equal(1);
                rows.Query().TopKNear("$.Embedding", new[] { 120f, 0f }, 1).ToArray().Select(x => x["_id"].AsInt32).Should().Equal(20);
            }
        }

        private static List<KeyValuePair<byte, BsonExpression>> CreateIndexes(LiteEngine engine)
        {
            var result = new List<KeyValuePair<byte, BsonExpression>>();
            foreach (var text in Expressions)
            {
                var expression = BsonExpression.Create(text);
                engine.EnsureIndex("docs", "i" + result.Count, expression, false).Should().BeTrue(text);
                result.Add(new KeyValuePair<byte, BsonExpression>((byte)(result.Count + 1), expression));
            }
            return result;
        }

        // The oracle: the public enumerable evaluation and LINQ, as every write used before.
        private static string[] ExpectedKeys(IEnumerable<KeyValuePair<byte, BsonExpression>> indexes, BsonDocument document, Collation collation) =>
            indexes.SelectMany(index => index.Value.Execute(document, collation).Distinct().Select(key => Text(index.Key, key))).ToArray();

        internal static string[] StoredKeys(LiteEngine engine, BsonValue id)
        {
            engine.BeginTrans().Should().BeTrue();
            try
            {
                var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Read, "docs", false);
                var indexer = new IndexService(snapshot, Collation.Binary, uint.MaxValue);
                var pk = indexer.Find(snapshot.CollectionPage.PK, id, false, LiteDB.Query.Ascending);
                return pk == null ? null : indexer.GetNodeList(pk.NextNode).Select(node => Text(node.Slot, node.Key)).ToArray();
            }
            finally
            {
                engine.Rollback();
            }
        }

        private static string Text(byte slot, BsonValue key) => $"{slot}|{key.Type}|{key}";

        private static string Loose(string text)
        {
            var parts = text.Split(new[] { '|' }, 3);
            var numeric = parts[1] is "Int32" or "Int64" or "Double" or "Decimal";
            return parts[0] + "|" + (numeric ? "Number|" + Digits(parts[2]) : parts[1] + "|" + parts[2]);
        }

        private static string Digits(string number) => new string(number.Where(c => char.IsDigit(c) || c == '-').ToArray()).TrimEnd('0');
    }
}
