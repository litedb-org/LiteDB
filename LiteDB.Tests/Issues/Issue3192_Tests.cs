using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Coordinated;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// `Tags ALL > 1` tests the value itself where Tags is no array, `Tags[*] ALL > 1` tests nothing there. Both have the
    /// same Source, which was the key of the delegate cache and the text of a stored index, so one decided the result of
    /// the other. Also covers #3199.
    /// </summary>
    public class Issue3192_Tests
    {
        // {0} is the path in one of its two forms. {1} is a number of its own per case: the delegate cache is process-wide.
        public static IEnumerable<object[]> Shapes() => new[]
        {
            // text, result of the implicit form and of the [*] form for a document without Tags
            new object[] { "{0} ALL > {1}", false, true },
            new object[] { "({0} ALL > {1})", false, true },
            new object[] { "({0} ALL > {1}) AND 1 = 1", false, true },
            new object[] { "1 = 2 OR {0} ALL > {1}", false, true },
            new object[] { "({0} ALL > {1}) = true", false, true },
            new object[] { "{0} ALL BETWEEN {1} AND 99999999", false, true },
            new object[] { "{0} ALL IN [{1}]", false, true },
            new object[] { "{0} ANY < {1}", true, false },
            new object[] { "COUNT(MAP({0} => {1})) = 1", true, false },
            new object[] { "COUNT(FILTER({0} => @ < {1})) = 1", true, false },
            new object[] { "COUNT(SORT({0} => {1})) = 1", true, false },
            new object[] { "IIF({0} ALL > {1}, 1, 2) = 1", false, true },
            new object[] { "IIF(true, {0} ALL > {1}, 2) = true", false, true },
            new object[] { "[{0} ALL > {1}] = [true]", false, true },
            new object[] { "{ a: {0} ALL > {1} } = { a: true }", false, true },
            new object[] { "COUNT($.List[{0} ALL > {1}]) = 1", false, true },
            new object[] { "1 BETWEEN COUNT(MAP({0} => {1})) AND 1", true, true },
            new object[] { "0 BETWEEN COUNT(MAP({0} => {1})) AND 1", false, true },
        };

        private static int _unique = 31920000;

        private static (string, string) Pair(string shape)
        {
            var number = System.Threading.Interlocked.Increment(ref _unique).ToString();
            string Text(string path) => shape.Replace("{0}", path).Replace("{1}", number);
            return (Text("$.Tags"), Text("$.Tags[*]"));
        }

        [Theory]
        [MemberData(nameof(Shapes))]
        public void An_expression_keeps_its_result_whatever_ran_before(string shape, bool implicitResult, bool explicitResult)
        {
            var document = new BsonDocument { ["_id"] = 1, ["List"] = new BsonArray { 1 } };
            foreach (var implicitFirst in new[] { true, false })
            {
                var (implicitText, explicitText) = Pair(shape);
                var runs = new[] { (implicitText, implicitResult), (explicitText, explicitResult) };
                if (!implicitFirst) System.Array.Reverse(runs);

                // The second round finds both in the cache.
                foreach (var (text, expected) in runs.Concat(runs))
                    BsonExpression.Create(text).ExecuteScalar(document).AsBoolean.Should().Be(expected, text);
                foreach (var (text, expected) in runs)
                    WithoutCache(() => BsonExpression.Create(text).ExecuteScalar(document)).AsBoolean.Should().Be(expected, text);

                // The public text did not change.
                BsonExpression.Create(implicitText).Source.Should().Be(BsonExpression.Create(explicitText).Source);
            }
        }

        [Fact]
        public void Parallel_callers_get_the_result_of_their_own_expression()
        {
            var document = new BsonDocument { ["_id"] = 1 };
            for (var round = 0; round < 50; round++)
            {
                var (implicitText, explicitText) = Pair("{0} ALL > {1}");
                Parallel.For(0, 16, i =>
                {
                    var text = i % 2 == 0 ? implicitText : explicitText;
                    BsonExpression.Create(text).ExecuteScalar(document).AsBoolean.Should().Be(i % 2 != 0, text);
                });
            }
        }

        [Fact]
        public void Both_filters_select_their_own_rows_through_every_entry_point()
        {
            foreach (var implicitFirst in new[] { true, false })
            {
                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection("rows");
                rows.InsertBulk(Documents());
                var (implicitText, explicitText) = Pair("({0} ALL > 1 AND _id < {1})");
                var filters = new[] { (implicitText, Ids(x => Implicit(x).All(GreaterThanOne))), (explicitText, Ids(x => Explicit(x).All(GreaterThanOne))) };
                if (!implicitFirst) System.Array.Reverse(filters);

                foreach (var (filter, expected) in filters.Concat(filters))
                {
                    rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected, filter);
                    rows.Count(filter).Should().Be(expected.Length);
                    db.Execute("SELECT $ FROM rows WHERE " + filter).ToEnumerable().Count().Should().Be(expected.Length);
                    rows.UpdateMany("{ seen: true }", filter).Should().Be(expected.Length);
                }
                filters[0].Item2.Should().NotBeEquivalentTo(filters[1].Item2);
            }
        }

        [Fact]
        public void An_expression_parsed_again_by_the_library_keeps_its_result()
        {
            var document = new BsonDocument { ["_id"] = 1 };
            var (implicitText, explicitText) = Pair("{0} ALL > {1}");

            foreach (var (text, expected) in new[] { (implicitText, false), (explicitText, true) })
            {
                var expression = BsonExpression.Create(text);
                Query.And(expression, "_id = 1").ExecuteScalar(document).AsBoolean.Should().Be(expected, text);
                Query.Or(expression, "_id = 2").ExecuteScalar(document).AsBoolean.Should().Be(expected, text);

                var sent = CoordinatorProtocol.Expression(CoordinatorProtocol.Expression(expression));
                sent.ExecuteScalar(document).AsBoolean.Should().Be(expected, text);
                sent.Source.Should().Be(expression.Source);

                using var db = new LiteDatabase(":memory:");
                db.GetCollection("rows").Insert(document);
                var query = new Query();
                query.Where.Add(expression);
                db.Execute(query.ToSQL("rows")).ToEnumerable().Count().Should().Be(expected ? 1 : 0, text);
            }
        }

        [Theory]
        [InlineData("MAP(* => (@.Tags ALL > 31929001))", false)]
        [InlineData("MAP(* => (@.Tags[*] ALL > 31929001))", true)]
        public void A_grouped_sequence_keeps_its_items(string select, bool expected)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1 });

            // GROUP BY turns a sequence into one array per group, which it parses again.
            var group = rows.Query().GroupBy("_id").Select(select).ToList().Single();

            group.Values.Single().AsArray.Select(x => x.AsBoolean).Should().Equal(expected);
        }

        [Fact]
        public void Linq_and_text_do_not_disturb_each_other()
        {
            var mapper = new BsonMapper();
            var document = new BsonDocument { ["_id"] = 1 };
            foreach (var linqFirst in new[] { true, false })
            {
                BsonValue Linq() => mapper.GetExpression<Row, int>(x => x.Tags.Select(t => t + 1).Count()).ExecuteScalar(document);
                BsonValue Text() => BsonExpression.Create("COUNT(MAP($.Tags[*]=>(@+@p0)))", new BsonDocument { ["p0"] = 1 }).ExecuteScalar(document);
                if (linqFirst) { Linq().AsInt32.Should().Be(1); Text().AsInt32.Should().Be(0); }
                Text().AsInt32.Should().Be(0);
                Linq().AsInt32.Should().Be(1);
            }
        }

        [Theory]
        [InlineData("Direct", null)]
        [InlineData("Direct", "secret")]
        [InlineData("Shared", null)]
        [InlineData("Shared", "secret")]
        public void An_index_means_the_expression_it_was_created_with(string connection, string password)
        {
            using var file = new TempFile();
            var settings = new ConnectionString
            {
                Filename = file.Filename,
                Password = password,
                Connection = (ConnectionType)Enum.Parse(typeof(ConnectionType), connection)
            };
            var forms = new[]
            {
                ("implicit", "($.Tags ALL > 1)", (Func<BsonDocument, bool>)(x => Implicit(x).All(GreaterThanOne))),
                ("explicit", "($.Tags[*] ALL > 1)", x => Explicit(x).All(GreaterThanOne))
            };
            var documents = Documents().ToArray();

            using (var db = new LiteDatabase(settings))
            {
                var rows = db.GetCollection("rows");
                rows.InsertBulk(documents.Take(4));
                foreach (var (name, text, _) in forms) rows.EnsureIndex(name, text).Should().BeTrue();
                rows.InsertBulk(documents.Skip(4));
            }

            for (var opened = 0; opened < 2; opened++)
            {
                using var db = new LiteDatabase(settings);
                var rows = db.GetCollection("rows");
                foreach (var (name, text, model) in forms)
                {
                    rows.EnsureIndex(name, text).Should().BeFalse("it exists");
                    AssertKeys(rows, name, text, model);
                }

                // Writes of the reopened file use the stored text.
                foreach (var document in documents) rows.Update(document).Should().BeTrue();
                foreach (var (name, text, model) in forms) AssertKeys(rows, name, text, model);
                db.Rebuild(new RebuildOptions { Password = password });
            }
        }

        [Theory]
        [InlineData("COUNT(MAP($.Tags => @))", "COUNT(MAP($.Tags[*] => @))")]
        [InlineData("COUNT(MAP($.Tags[*] => @))", "COUNT(MAP($.Tags => @))")]
        public void A_computed_index_serves_only_the_expression_it_holds(string indexed, string other)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Documents());
            rows.EnsureIndex("counts", indexed);

            foreach (var text in new[] { indexed, other })
            {
                for (var n = 0; n < 3; n++)
                {
                    var filter = $"{text} = {n}";
                    var expected = Ids(x => (text.Contains("[*]") ? Explicit(x) : Implicit(x)).Count() == n);
                    IndexOf(rows.Query().Where(filter)).Should().Be(text == indexed ? "counts" : "_id", filter);
                    rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected, filter);
                }

                var either = $"{indexed} = 1 OR {other} = 0";
                rows.Find(either).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(
                    rows.FindAll().ToArray().Where(x => BsonExpression.Create(either).ExecuteScalar(x).AsBoolean).Select(x => x["_id"].AsInt32));
                IndexOf(rows.Query().OrderBy(text)).Should().Be(text == indexed ? "counts" : "_id");
                rows.Query().OrderBy(text).ToEnumerable()
                    .Select(x => (text.Contains("[*]") ? Explicit(x) : Implicit(x)).Count()).Should().BeInAscendingOrder(text);
            }
        }

        [Fact]
        public void Array_filters_still_use_the_index_on_the_items()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>("rows");
            rows.InsertBulk(Enumerable.Range(1, 50).Select(i => new Row { Id = i, Tags = new List<int> { i, i + 1 } }));
            rows.EnsureIndex("tags", x => x.Tags);

            IndexOf(rows.Query().Where("$.Tags ANY = 7")).Should().Be("tags");
            IndexOf(rows.Query().Where("$.Tags[*] ANY = 7")).Should().Be("tags");
            IndexOf(rows.Query().Where(x => x.Tags.Contains(7))).Should().Be("tags");
            IndexOf(rows.Query().Where(x => x.Tags.Any(t => t == 7))).Should().Be("tags");
            rows.Count(x => x.Tags.Contains(7)).Should().Be(2);
            rows.Count("$.Tags ANY = 7").Should().Be(2);
            rows.Count("$.Tags[*] ANY = 7").Should().Be(2);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_index_stored_by_an_earlier_version_stays_as_it_is(bool readOnly)
        {
            // Earlier versions stored the shared Source, which parses to the [*] form.
            const string stored = "($.Tags[*] ALL>1)";
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("rows").InsertBulk(Documents());
                db.GetCollection("rows").EnsureIndex("old", stored);
            }

            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = readOnly }))
            {
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("old", "($.Tags ALL > 1)").Should().BeFalse("applications ensure their indexes at every start");
                rows.EnsureIndex("($.Tags ALL > 1)").Should().BeFalse();
                rows.EnsureIndex("old", stored).Should().BeFalse();
                Action other = () => rows.EnsureIndex("old", "($.Tags ALL > 2)");
                other.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);

                db.Execute("SELECT expression FROM $indexes WHERE name = 'old'").ToEnumerable().Single()["expression"].AsString.Should().Be(stored);
                AssertKeys(rows, "old", stored, x => Explicit(x).All(GreaterThanOne));
                rows.Find("($.Tags ALL > 1) IN [true]").Select(x => x["_id"].AsInt32)
                    .Should().BeEquivalentTo(Ids(x => Implicit(x).All(GreaterThanOne)));
            }
        }

        [Fact]
        public void A_unique_index_is_not_reported_for_one_that_is_not_unique()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("COUNT(MAP($.Tags => @))").Should().BeTrue();

            Action unique = () => rows.EnsureIndex("COUNT(MAP($.Tags[*] => @))", true);

            unique.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
        }

        internal static IEnumerable<BsonDocument> Documents() => new[]
        {
            new BsonDocument { ["_id"] = 1 },
            new BsonDocument { ["_id"] = 2, ["Tags"] = BsonValue.Null },
            new BsonDocument { ["_id"] = 3, ["Tags"] = 0 },
            new BsonDocument { ["_id"] = 4, ["Tags"] = 5 },
            new BsonDocument { ["_id"] = 5, ["Tags"] = new BsonArray() },
            new BsonDocument { ["_id"] = 6, ["Tags"] = new BsonArray { 2, 3 } },
            new BsonDocument { ["_id"] = 7, ["Tags"] = new BsonArray { 0, 5 } },
            new BsonDocument { ["_id"] = 8, ["Tags"] = new byte[] { 2, 9 } },
        };

        // The two meanings, written without LiteDB expressions.
        internal static IEnumerable<BsonValue> Explicit(BsonDocument document) =>
            document["Tags"].IsArray ? document["Tags"].AsArray : Enumerable.Empty<BsonValue>();

        internal static IEnumerable<BsonValue> Implicit(BsonDocument document) =>
            document["Tags"].IsArray ? document["Tags"].AsArray :
            document["Tags"].IsBinary ? document["Tags"].AsBinary.Select(x => new BsonValue((int)x)) :
            new[] { document["Tags"] };

        private static bool GreaterThanOne(BsonValue value) => value.IsNumber && value.AsInt32 > 1;

        private static int[] Ids(Func<BsonDocument, bool> model) => Documents().Where(model).Select(x => x["_id"].AsInt32).ToArray();

        private static string IndexOf<T>(ILiteQueryable<T> query) => query.GetPlan()["index"]["name"].AsString;

        // The search runs on the index alone, so its rows show the keys.
        private static void AssertKeys(ILiteCollection<BsonDocument> rows, string index, string text, Func<BsonDocument, bool> model)
        {
            foreach (var key in new[] { true, false })
            {
                var filter = text + " IN [" + (key ? "true" : "false") + "]";
                IndexOf(rows.Query().Where(filter)).Should().Be(index, filter);
                rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Ids(x => model(x) == key), filter);
            }
        }

        internal static T WithoutCache<T>(Func<T> action)
        {
            BsonExpression.DisableCompilationCache = true;
            try { return action(); }
            finally { BsonExpression.DisableCompilationCache = false; }
        }

        public class Row
        {
            public int Id { get; set; }
            public List<int> Tags { get; set; }
        }
    }
}
