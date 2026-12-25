using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
#if NET8_0_OR_GREATER
using LiteDB.Client.Coordinated;
#endif
using LiteDB.Engine;
using LiteDB.Vector;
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
            new object[] { "IIF({0} ALL > {1}, [1], [2]) ANY = 1", false, true },
            new object[] { "IIF(false, 2, {0} ALL > {1}) = true", false, true },
            new object[] { "ARRAY(SORT([1, 2] => @, IIF({0} ALL > {1}, 'desc', 'asc'))) = [2, 1]", false, true },
            new object[] { "COUNT(MAP(MAP({0} => {1}) => @)) = 1", true, false },
            new object[] { "[MAP({0} => {1})] = [[{1}]]", true, false },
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
                // The helpers take text, so the expression becomes a string.
                BsonExpression.Create("(" + (string)expression + ")").ExecuteScalar(document).AsBoolean.Should().Be(expected, text);
                Query.EQ(BsonExpression.Create("(" + text + ")"), true).ExecuteScalar(document).AsBoolean.Should().Be(expected, text);

#if NET8_0_OR_GREATER
                var sent = CoordinatorProtocol.Expression(CoordinatorProtocol.Expression(expression));
                sent.ExecuteScalar(document).AsBoolean.Should().Be(expected, text);
                sent.Source.Should().Be(expression.Source);
#endif

                using var db = new LiteDatabase(":memory:");
                db.GetCollection("rows").Insert(document);
                var query = new Query();
                query.Where.Add(expression);
                db.Execute(query.ToSQL("rows")).ToEnumerable().Count().Should().Be(expected ? 1 : 0, text);
                (db.GetCollection("rows").FindOne((BsonExpression)(text + " AND _id < @0"), 9) != null).Should().Be(expected, text);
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
        public void Either_form_beside_the_other_finds_its_rows_with_an_index_on_one()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Documents());
            rows.EnsureIndex("items", "COUNT(MAP($.Tags[*] => @))");
            var expected = Ids(x => Implicit(x).Count() == 1 || Explicit(x).Count() == 5);

            foreach (var filter in new[]
            {
                "COUNT(MAP($.Tags => @)) = 1 OR COUNT(MAP($.Tags[*] => @)) = 5",
                "COUNT(MAP($.Tags[*] => @)) = 5 OR COUNT(MAP($.Tags => @)) = 1"
            })
                rows.Find(filter).Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected, filter);
        }

        [Fact]
        public void A_filter_rebuilt_by_the_optimizer_keeps_its_form()
        {
            foreach (var implicitFirst in new[] { true, false })
            {
                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection("rows");
                rows.InsertBulk(Documents());
                foreach (var shape in new[] { "(({0} ALL > 1) AND true) OR ({0} ALL IN [-{1}])", "(({0} ALL > 1 AND _id < {1}) OR false) AND (_id > 0 OR false)" })
                {
                    var (implicitText, explicitText) = Pair(shape);
                    foreach (var isImplicit in new[] { implicitFirst, !implicitFirst, implicitFirst })
                    {
                        var expected = Ids(x => (isImplicit ? Implicit(x) : Explicit(x)).All(GreaterThanOne));
                        rows.Find(isImplicit ? implicitText : explicitText).Select(x => x["_id"].AsInt32)
                            .Should().BeEquivalentTo(expected, shape);
                    }
                }

                // This one becomes `field IN ARRAY(Tags)`.
                rows.DeleteAll();
                rows.Insert(new BsonDocument { ["_id"] = 1, ["Tags"] = 1 });
                foreach (var isImplicit in new[] { implicitFirst, !implicitFirst, implicitFirst })
                    rows.Count((isImplicit ? "$.Tags" : "$.Tags[*]") + " ANY = $._id").Should().Be(isImplicit ? 1 : 0);
            }
        }

        [Theory]
        [InlineData("$.Items[@.Tags[*] ALL > 1].v", "$.Items[@.Tags ALL > 1].v", "1")]
        [InlineData("MAP($.Items[*] => @.Tags[*] ALL > 1)", "MAP($.Items[*] => @.Tags ALL > 1)", "true")]
        public void An_index_with_another_condition_inside_is_not_used(string indexed, string other, string value)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            foreach (var (id, tags) in new[] { (1, (BsonValue)0), (2, new BsonArray { 5 }) })
                rows.Insert(new BsonDocument { ["_id"] = id, ["Items"] = new BsonArray { new BsonDocument { ["Tags"] = tags, ["v"] = 1 } } });
            rows.EnsureIndex("items", indexed);

            rows.Find($"{indexed} ANY = {value}").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 });
            rows.Find($"{other} ANY = {value}").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 2 });
            IndexOf(rows.Query().Where($"{indexed} ANY = {value}")).Should().Be("items");

            // An index on the other condition holds its keys and serves it.
            rows.EnsureIndex("other", other).Should().BeTrue();
            IndexOf(rows.Query().Where($"{other} ANY = {value}")).Should().Be("other");
            rows.Find($"{other} ANY = {value}").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 2 });
        }

        [Fact]
        public void A_range_and_a_logical_and_do_not_share_a_function()
        {
            var number = System.Threading.Interlocked.Increment(ref _unique);
            var values = new BsonDocument { ["_id"] = 5, ["r"] = true, ["s"] = false };

            BsonExpression.Create($"_id BETWEEN $.r AND $.s{number}").ExecuteScalar(values);
            BsonExpression.Create($"$.r AND $.s{number}").ExecuteScalar(new BsonDocument { ["r"] = true, ["s" + number] = false })
                .Should().Be(new BsonValue(false));

            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Enumerable.Range(1, 9).Select(i => new BsonDocument { ["_id"] = i }));
            BsonExpression.Create($"@a{number} AND @b", new BsonDocument { ["a" + number] = true, ["b"] = true }).ExecuteScalar().AsBoolean.Should().BeTrue();
            rows.Count($"_id BETWEEN @a{number} AND @b", new BsonDocument { ["a" + number] = 3, ["b"] = 6 }).Should().Be(4);
        }

        [Fact]
        public void A_vector_search_reads_the_expression_it_was_given()
        {
            const string implicitText = "IIF($.Tags ALL > 1, $.v, [0, 1])";
            const string explicitText = "IIF($.Tags[*] ALL > 1, $.v, [0, 1])";
            foreach (var indexed in new[] { false, true })
            {
                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["Tags"] = 0, ["v"] = new BsonVector(new[] { 1f, 0f }) });
                rows.Insert(new BsonDocument { ["_id"] = 2, ["Tags"] = 5, ["v"] = new BsonVector(new[] { 0.9f, 0.1f }) });
                if (indexed)
                {
                    rows.EnsureIndex("implicit", implicitText, new VectorIndexOptions(2)).Should().BeTrue();
                    rows.EnsureIndex("explicit", explicitText, new VectorIndexOptions(2)).Should().BeTrue();
                    rows.EnsureIndex("implicit", implicitText, new VectorIndexOptions(2)).Should().BeFalse();
                }

                foreach (var (text, ids) in new[] { (implicitText, new[] { 2 }), (explicitText, new[] { 1, 2 }) })
                {
                    var near = rows.Query().WhereNear(BsonExpression.Create(text), new[] { 1f, 0f }, 0.5);
                    if (indexed) IndexOf(near).Should().Be(text == implicitText ? "implicit" : "explicit");
                    near.ToEnumerable().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(ids, text);
                    rows.Query().TopKNear(BsonExpression.Create(text), new[] { 1f, 0f }, 1).ToEnumerable()
                        .Select(x => x["_id"].AsInt32).Should().Equal(ids[0]);
                }
                Action mixed = () => rows.Query().WhereNear(BsonExpression.Create(implicitText), new[] { 1f, 0f }, 0.5)
                    .TopKNear(BsonExpression.Create(explicitText), new[] { 1f, 0f }, 1);
                mixed.Should().Throw<InvalidOperationException>();
            }
        }

        [Fact]
        public void Every_clause_of_the_sql_text_keeps_the_form()
        {
            var query = new Query { Select = "{ x: COUNT(MAP($.S => @)) }", GroupBy = "COUNT(MAP($.G => @))", Having = "$.H ANY = 1" };
            query.OrderBy.Add(new QueryOrder("COUNT(MAP($.O => @))", Query.Ascending));
            query.Where.Add("$.W ANY = 1");
            query.Includes.Add("$.I");

            query.ToSQL("rows").Should().NotContain("[*]");
            query.VectorField = "$.v";
            query.VectorTarget = new[] { 1f };
            query.ToSQL("rows").Should().NotContain("[*]");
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
            var linq = new BsonMapper().GetExpression<Row, bool>(x => x.Tags.AsEnumerable().Any(t => t == 7));
            IndexOf(rows.Query().Where(linq)).Should().Be("tags");
            IndexOf(rows.Query().Where(Query.And(linq, "_id > 0"))).Should().Be("tags");
            rows.Count(x => x.Tags.Contains(7)).Should().Be(2);
            rows.Count("$.Tags ANY = 7").Should().Be(2);
            rows.Count("$.Tags[*] ANY = 7").Should().Be(2);
        }

        [Theory]
        [InlineData("MAP($.Items => @.Name)")]
        [InlineData("MAP($.Items[*] => @.Name)")]
        public void An_index_on_items_serves_both_forms_and_survives_an_include(string indexed)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 0, ["Items"] = new BsonDocument { ["Name"] = "none" } });
            rows.InsertBulk(Enumerable.Range(1, 50).Select(i => new BsonDocument
                { ["_id"] = i, ["Items"] = new BsonArray { new BsonDocument { ["Name"] = "n" + i } } }));
            rows.EnsureIndex("names", indexed);
            rows.Insert(new BsonDocument { ["_id"] = 100, ["Items"] = new BsonDocument { ["Name"] = "none" } });

            db.Execute("SELECT expression FROM $indexes WHERE name = 'names'").ToEnumerable().Single()["expression"].AsString
                .Should().Be("MAP($.Items[*]=>@.Name)");
            // The first keys and those of later writes come from the same text.
            rows.Count("MAP($.Items[*] => @.Name) ANY = 'none'").Should().Be(0);
            foreach (var form in new[] { "$.Items", "$.Items[*]" })
            {
                var filter = $"MAP({form} => @.Name) ANY = 'n7'";
                IndexOf(rows.Query().Where(filter)).Should().Be("names", filter);
                IndexOf(rows.Query().Include("$.Customer").Where(filter)).Should().Be("names", filter);
                rows.Count(filter).Should().Be(1);
            }
        }

        /// <summary>
        /// An earlier version could compute the keys with one form and store the text of both. The cache is given the
        /// function of the other form to write such an index.
        /// </summary>
        [Fact]
        public void A_rebuild_repairs_keys_that_an_earlier_version_computed_with_the_other_form()
        {
            var (implicitText, explicitText) = Pair("({0} ALL > 1 AND _id < {1})");
            var cache = (CompiledExpressionCache)typeof(BsonExpression)
                .GetField("_compiledCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var stored = BsonExpression.Create(implicitText).Source;
            var function = BsonExpression.Create(implicitText);
            cache.Add<BsonExpressionScalarDelegate>(stored, (source, root, current, collation, parameters) =>
                function.ExecuteScalar(source, root, current, collation, parameters));
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("rows").InsertBulk(Documents());
                db.GetCollection("rows").EnsureIndex("old", stored);
            }

            WithoutCache(() =>
            {
                using var db = new LiteDatabase(file.Filename);
                var rows = db.GetCollection("rows");
                int[] Find(string text) => rows.Find(text + " IN [true]").Select(x => x["_id"].AsInt32).ToArray();
                var expected = Ids(x => Explicit(x).All(GreaterThanOne));

                Find(explicitText).Should().NotBeEquivalentTo(expected, "the index holds the keys of the other form");
                Find(implicitText).Should().BeEquivalentTo(Ids(x => Implicit(x).All(GreaterThanOne)), "it does not use that index");
                db.Rebuild();
                Find(explicitText).Should().BeEquivalentTo(expected);
                IndexOf(rows.Query().Where(explicitText + " IN [true]")).Should().Be("old");

                // Dropping it is how the implicit form gets its index back.
                rows.DropIndex("old").Should().BeTrue();
                rows.EnsureIndex("old", implicitText).Should().BeTrue();
                IndexOf(rows.Query().Where(implicitText + " IN [true]")).Should().Be("old");
                return true;
            }).Should().BeTrue();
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
