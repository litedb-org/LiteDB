using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// FIRST and LAST of an empty list, and MATCH on a value that is not a string, returned a CLR null
    /// instead of BsonValue.Null. An index on such an expression rejected the document with a
    /// NullReferenceException (#3191).
    /// </summary>
    public class Issue3191_Tests
    {
        private const string First = "FIRST($.Tags[*])";
        private const string Last = "LAST($.Tags[*])";
        private const string Match = "MATCH($.Name, '^x([0-9])', 1)";

        private static readonly string[] _predicates =
        {
            "{0} = null", "{0} != null", "{0} > null", "{0} >= null", "{0} < 5", "{0} <= 7", "{0} = 7", "{0} > 1",
            "{0} = '7'", "{0} BETWEEN null AND 5", "{0} IN [null, 9]", "{0} IN [7, '7']", "{0} = null OR {0} = 9"
        };

        public static IEnumerable<object[]> Cases() =>
            from expression in new[] { First, Last, Match }
            from mode in new[] { "", "Password=secret;", "Connection=shared;", "Connection=shared;Password=secret;" }
            select new object[] { expression, mode };

        /// <summary>Documents with the key the index must hold, worked out by hand (FIRST, LAST, MATCH).</summary>
        private static BsonDocument[] Documents() => new[]
        {
            Document(1, new BsonArray { 7, 1 }, "x7"),
            Document(2, new BsonArray(), 5),
            Document(3, null, null),
            Document(4, new BsonArray { BsonValue.Null }, BsonValue.Null),
            Document(5, 7, new BsonArray()),
            Document(6, new BsonArray { 1, 9 }, "x9"),
            Document(7, new BsonArray { BsonValue.Null, 7 }, "none"),
            Document(8, new BsonDocument(), new BsonDocument())
        };

        private static BsonValue[] ExpectedKeys(string expression)
        {
            var none = BsonValue.Null;
            if (expression == First) return new BsonValue[] { 7, none, none, none, none, 1, none, none };
            if (expression == Last) return new BsonValue[] { 1, none, none, none, none, 9, 7, none };
            return new BsonValue[] { "7", none, none, none, none, "9", none, none };
        }

        private static BsonDocument Document(int id, BsonValue tags, BsonValue name)
        {
            var document = new BsonDocument { ["_id"] = id };
            if (!ReferenceEquals(tags, null)) document["Tags"] = tags;
            if (!ReferenceEquals(name, null)) document["Name"] = name;
            return document;
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Insert_and_reopen_and_rebuild(string expression, string mode)
        {
            using var file = new TempFile();
            using (var db = Open(file, mode))
            {
                db.GetCollection("indexed").EnsureIndex("ix", expression).Should().BeTrue();
                foreach (var document in Documents()) db.GetCollection("indexed").Insert(document);
                db.GetCollection("scanned").Insert(Documents());
                VerifyAll(db, expression, ExpectedKeys(expression));
            }

            using (var db = Open(file, mode))
            {
                VerifyAll(db, expression, ExpectedKeys(expression));
                db.Rebuild();
                VerifyAll(db, expression, ExpectedKeys(expression));
            }

            using (var db = Open(file, mode)) VerifyAll(db, expression, ExpectedKeys(expression));
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Create_index_over_existing_documents(string expression, string mode)
        {
            using var file = new TempFile();
            using (var db = Open(file, mode))
            {
                db.GetCollection("indexed").Insert(Documents());
                db.GetCollection("scanned").Insert(Documents());
                db.GetCollection("indexed").EnsureIndex("ix", expression).Should().BeTrue();
                VerifyAll(db, expression, ExpectedKeys(expression));
            }

            using (var db = Open(file, mode)) VerifyAll(db, expression, ExpectedKeys(expression));
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public void Update_upsert_and_delete(string expression, string mode)
        {
            using var file = new TempFile();
            using (var db = Open(file, mode))
            {
                foreach (var name in new[] { "indexed", "scanned" })
                {
                    var collection = db.GetCollection(name);
                    if (name == "indexed") collection.EnsureIndex("ix", expression);
                    collection.Insert(Enumerable.Range(1, 5).Select(id => Document(id, new BsonArray { 7 }, "x7")));

                    collection.Update(Document(1, new BsonArray(), 5)).Should().BeTrue();
                    collection.Upsert(Document(2, null, null)).Should().BeFalse();
                    collection.Upsert(Document(6, new BsonArray(), BsonValue.Null)).Should().BeTrue();
                    collection.UpdateMany("{ Tags: [], Name: null }", "_id = 3").Should().Be(1);
                    collection.Update(Document(1, new BsonArray { 7 }, "x7")).Should().BeTrue("a null key can be replaced again");
                    collection.Delete(2).Should().BeTrue();
                }

                Verify(db);
            }

            using (var db = Open(file, mode)) Verify(db);

            void Verify(LiteDatabase db)
            {
                BsonValue key = expression == Match ? (BsonValue)"7" : 7;
                VerifyAll(db, expression, new[] { key, null, BsonValue.Null, key, key, BsonValue.Null });
            }
        }

        [Theory]
        [InlineData(First)]
        [InlineData(Last)]
        [InlineData(Match)]
        public void Transactions_commit_and_roll_back_null_keys(string expression)
        {
            using var file = new TempFile();
            using (var db = Open(file, ""))
            {
                db.GetCollection("indexed").EnsureIndex("ix", expression);
                db.BeginTrans().Should().BeTrue();
                foreach (var document in Documents()) db.GetCollection("indexed").Insert(document);
                db.GetCollection("scanned").Insert(Documents());
                db.Commit().Should().BeTrue();

                db.BeginTrans().Should().BeTrue();
                db.GetCollection("indexed").Insert(Document(9, new BsonArray(), 5));
                db.Rollback().Should().BeTrue();
                VerifyAll(db, expression, ExpectedKeys(expression));
            }

            using (var db = Open(file, "")) VerifyAll(db, expression, ExpectedKeys(expression));
        }

        /// <summary>A unique index holds one null, exactly like a unique index on a missing plain field.</summary>
        [Theory]
        [InlineData(First)]
        [InlineData(Last)]
        [InlineData(Match)]
        [InlineData("$.Missing")]
        public void Unique_index_accepts_one_null_key(string expression)
        {
            using var db = new LiteDatabase(new MemoryStream());
            var collection = db.GetCollection("indexed");
            collection.EnsureIndex("ix", expression, true);
            collection.Insert(Document(1, new BsonArray(), 5));

            foreach (var second in new[] { Document(2, new BsonArray(), 5), Document(2, null, null) })
            {
                collection.Invoking(x => x.Insert(second)).Should().Throw<LiteException>()
                    .Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            }

            collection.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1);
            collection.Find($"{expression} = null").Select(x => x["_id"].AsInt32).Should().Equal(1);

            db.GetCollection("late").Insert(new[] { Document(1, new BsonArray(), 5), Document(2, null, null) });
            db.GetCollection("late").Invoking(x => x.EnsureIndex("ix", expression, true)).Should().Throw<LiteException>()
                .Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
        }

        [Theory]
        [InlineData("FIRST([])")]
        [InlineData("LAST([])")]
        [InlineData("FIRST($.Tags[*])")]
        [InlineData("LAST($.Tags[*])")]
        [InlineData("FIRST($.Tags[@ > 5])")]
        [InlineData("LAST(FILTER($.Tags => @ > 5))")]
        [InlineData("MATCH($._id, 'a', 0)")]
        [InlineData("MATCH('a', 1, 0)")]
        [InlineData("COALESCE(FIRST($.Tags[*]), null)")]
        [InlineData("UPPER(LAST($.Tags[*]))")]
        [InlineData("FIRST($.Tags[*]) + 1")]
        [InlineData("FIRST(MAP([1] => MATCH(@, 'a', 0)))")]
        public void Expression_without_a_value_gives_bson_null(string source)
        {
            var document = new BsonDocument { ["_id"] = 1, ["Tags"] = new BsonArray() };
            var expression = BsonExpression.Create(source);

            Assert.Same(BsonValue.Null, expression.ExecuteScalar(document));
            Assert.Same(BsonValue.Null, expression.Execute(document).Single());
            BsonExpression.Create($"{source} = null").ExecuteScalar(document).AsBoolean.Should().BeTrue();
        }

        [Fact]
        public void Projection_order_group_and_aggregate_accept_empty_lists()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var collection = db.GetCollection("docs");
            collection.Insert(Documents());

            collection.Query().Select(First).ToList().Select(x => x.AsDocument["Tags"])
                .Should().Equal(ExpectedKeys(First));
            collection.Query().OrderBy(First).Select("_id").ToList().Select(x => x["_id"].AsInt32)
                .Skip(6).Should().Equal(6, 1);

            using (var reader = db.Execute($"SELECT {{ key: @key, n: COUNT(*) }} FROM docs GROUP BY {First}"))
            {
                reader.ToEnumerable().ToDictionary(x => x["key"], x => x["n"].AsInt32)
                    .Should().Equal(new Dictionary<BsonValue, int> { [BsonValue.Null] = 6, [1] = 1, [7] = 1 });
            }

            using (var reader = db.Execute("SELECT { first: FIRST(*._id), last: LAST(*._id) } FROM docs WHERE _id > 100"))
            {
                var row = reader.ToEnumerable().Single();
                row["first"].IsNull.Should().BeTrue();
                row["last"].IsNull.Should().BeTrue();
            }

            using (var reader = db.Execute("SELECT FIRST(*._id) FROM docs WHERE _id > 100"))
            {
                reader.ToEnumerable().Single().AsDocument.Values.Single().IsNull.Should().BeTrue();
            }
        }

        [Fact]
        public void Linq_first_or_default_with_predicate_can_be_indexed()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var collection = db.GetCollection<Order>("orders");
            collection.EnsureIndex("ix", x => x.Lines.FirstOrDefault(line => line.Open));
            collection.Insert(new Order { Id = 1, Lines = new List<Line>() });
            collection.Insert(new Order { Id = 2, Lines = new List<Line> { new Line { Name = "closed", Amount = 1 } } });
            collection.Insert(new Order { Id = 3, Lines = new List<Line> { new Line { Name = "open", Amount = 9, Open = true } } });

            var query = collection.Query().Where(x => x.Lines.FirstOrDefault(line => line.Open) == null);
            query.GetPlan()["index"]["name"].AsString.Should().Be("ix");
            query.ToList().Select(x => x.Id).OrderBy(x => x).Should().Equal(1, 2);
            collection.Find(x => x.Lines.FirstOrDefault(line => line.Open) != null).Single().Id.Should().Be(3);

            // A member of the missing item is null as well.
            collection.Find(x => x.Lines.LastOrDefault(line => line.Amount > 5).Name == null)
                .Select(x => x.Id).OrderBy(x => x).Should().Equal(1, 2);
        }

        private static LiteDatabase Open(TempFile file, string mode) => new LiteDatabase($"Filename={file.Filename};{mode}");

        /// <summary>
        /// keys[i] is the key of document i + 1, or a CLR null when that document was deleted. The index, a full
        /// scan of the same documents and SELECT must all agree with it.
        /// </summary>
        private static void VerifyAll(LiteDatabase db, string expression, BsonValue[] keys)
        {
            var indexed = db.GetCollection("indexed");
            var scanned = db.GetCollection("scanned");
            var expected = keys.Select((key, i) => new KeyValuePair<int, BsonValue>(i + 1, key))
                .Where(x => !ReferenceEquals(x.Value, null)).ToArray();

            Dump(indexed.FindAll()).Should().Equal(Dump(scanned.FindAll()));
            db.Execute($"SELECT {{ _id, key: {expression} }} FROM indexed ORDER BY _id").ToEnumerable()
                .Select(x => (x["_id"].AsInt32, x["key"])).Should().Equal(expected.Select(x => (x.Key, x.Value)));

            // Every document has exactly one entry, in key order.
            var order = indexed.Query().OrderBy(expression);
            PlannedIndex(order).Should().Be("ix");
            var keyOf = expected.ToDictionary(x => x.Key, x => x.Value);
            var walked = order.ToList().Select(x => x["_id"].AsInt32).ToArray();
            walked.OrderBy(x => x).Should().Equal(expected.Select(x => x.Key));
            walked.Select(x => keyOf[x]).Should().Equal(expected.Select(x => x.Value).OrderBy(x => x));

            foreach (var format in _predicates)
            {
                var predicate = string.Format(format, expression);
                var byIndex = indexed.Query().Where(predicate);
                var byScan = scanned.Query().Where(predicate);
                if (!format.Contains("!=")) PlannedIndex(byIndex).Should().Be("ix", predicate);
                PlannedIndex(byScan).Should().Be("_id", predicate);
                Ids(byIndex).Should().Equal(Ids(byScan), predicate);
            }

            Ids(indexed.Query().Where($"{expression} = null")).Should()
                .Equal(expected.Where(x => x.Value.IsNull).Select(x => x.Key));
        }

        private static string PlannedIndex(ILiteQueryable<BsonDocument> query) =>
            query.GetPlan()["index"]["name"].AsString;

        private static int[] Ids(ILiteQueryable<BsonDocument> query) =>
            query.ToList().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();

        private static string[] Dump(IEnumerable<BsonDocument> documents) =>
            documents.OrderBy(x => x["_id"]).Select(x => x.ToString()).ToArray();

        private class Order
        {
            public int Id { get; set; }
            public List<Line> Lines { get; set; }
        }

        private class Line
        {
            public string Name { get; set; }
            public int Amount { get; set; }
            public bool Open { get; set; }
        }
    }
}
