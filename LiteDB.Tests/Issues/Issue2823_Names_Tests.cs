using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Names, fields and index keys that v4 accepts and the current version does not: they must not stop an upgrade,
    /// and an index must keep its meaning. names.db was written by LiteDB 4.1.4 (see tools/DuplicateKeysFixture).
    /// </summary>
    [Collection(nameof(Issue2823_Tests))]
    public class Issue2823_Names_Tests
    {
        [Fact]
        public void Collections_get_a_valid_name_that_no_other_one_has()
        {
            using var file = new Issue2823_Tests.V4File("names.db");

            for (var open = 0; open < 2; open++)
            {
                using var db = file.Open();
                var expected = new Dictionary<string, string>
                {
                    ["my_data"] = "my_data", ["my-data"] = "my_data_2", ["2019"] = "_2019", ["-files"] = "_files_2",
                    ["-rebuild-errors"] = "_rebuild_errors_2", ["Gr\u00fcn-1"] = "Gr\u00fcn_1"
                };

                foreach (var name in expected) db.GetCollection(name.Value).FindAll().Single()["name"].AsString.Should().Be(name.Key);

                db.GetCollectionNames().Should().BeEquivalentTo(expected.Values.Concat(new[] { "fields", "indexes", "limits", "_rebuild_errors" }));
                Errors(db).Where(x => x["exception"]["code"] == LiteException.INVALID_COLLECTION_NAME).Select(x => x["collection"].AsString)
                    .Should().BeEquivalentTo(expected.Where(x => x.Key != x.Value).Select(x => x.Value));
            }

            file.AssertUpgraded();
        }

        [Fact]
        public void Indexes_on_fields_with_a_dash_find_the_documents()
        {
            using var file = new Issue2823_Tests.V4File("names.db");

            for (var open = 0; open < 2; open++)
            {
                using var db = file.Open();
                var fields = db.GetCollection("fields");

                var indexes = Indexes(db, "fields");
                indexes.Keys.Should().BeEquivalentTo("_id", "firstname", "_2nd", "index", "root", "path", "text", "minus");
                indexes["minus"]["expression"].AsString.Should().Be("$.[\"n--1\"]", "v4 reads all of it as the name of a field");
                indexes["firstname"]["expression"].AsString.Should().Be("$.[\"first-name\"]");
                indexes["firstname"]["unique"].AsBoolean.Should().BeTrue();
                indexes["root"]["expression"].AsString.Should().Be("$.[\"first-name\"]");

                for (var i = 1; i <= 3; i++)
                {
                    Seek(fields, "$.[\"first-name\"]", "first" + i, "firstname", "root").Should().Equal(i);
                    Seek(fields, "$.[\"2nd\"]", "second" + i, "_2nd").Should().Equal(i);
                    Seek(fields, indexes["index"]["expression"], "umlaut" + i, "index").Should().Equal(i);
                    Seek(fields, indexes["text"]["expression"], "first" + i + "\\n-$.x", "text").Should().Equal(i);
                    foreach (var key in new[] { "x" + i, "y" + i })
                        Seek(fields, indexes["path"]["expression"].AsString + " ANY", key, "path").Should().Equal(i);
                }

                fields.Invoking(x => x.Insert(new BsonDocument { ["first-name"] = "first2" })).Should().Throw<LiteException>();
                Errors(db).Where(x => x["collection"] == "fields").Select(x => x["message"].AsString.Split('`')[1]).Should().BeEquivalentTo("2nd", "\u00e4");
            }
        }

        [Fact]
        public void Index_names_that_become_equal_get_a_number()
        {
            using var file = new Issue2823_Tests.V4File("names.db");
            using var db = file.Open();
            var longName = new string('L', 32);

            var indexes = Indexes(db, "indexes");
            indexes.Remove("_id");
            indexes.ToDictionary(x => x.Key, x => x.Value["expression"].AsString).Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["AddressCity"] = "$.AddressCity", ["AddressCity_2"] = "$.Address.City",
                ["firstname"] = "$.firstname", ["firstname_2"] = "$.first_name",
                [longName] = "$." + longName + "a", [longName.Substring(2) + "_2"] = "$." + longName + "b"
            });
            Errors(db).Where(x => x["collection"] == "indexes").Should().HaveCount(3)
                .And.OnlyContain(x => x["exception"]["code"] == LiteException.INVALID_INDEX_NAME);
        }

        [Fact]
        public void Index_with_a_key_that_is_not_accepted_any_more_is_left_out_and_reported()
        {
            using var file = new Issue2823_Tests.V4File("names.db");
            using var db = file.Open();

            db.GetCollection("limits").FindAll().Select(x => x["value"]).Should().Equal(BsonValue.MinValue, BsonValue.MaxValue, 5);
            Indexes(db, "limits").Keys.Should().BeEquivalentTo("_id", "other");
            Errors(db).Single(x => x["collection"] == "limits")["message"].AsString.Should().Contain("Index 'value'").And.Contain("_id 1");
        }

        [Theory]
        [InlineData("$.name", "$.name")]
        [InlineData("$.a.b-c.d", "$.a.[\"b-c\"].d")]
        [InlineData("$name", "$.name")]
        [InlineData("$.a$b", "$.a$b")]
        [InlineData("$.2019", "$.[\"2019\"]")]
        [InlineData("$.a-1", "$.[\"a-1\"]")]
        [InlineData("$.a - 1", "$.a - 1")]
        [InlineData("$.a[0].b-c", "$.a[0].[\"b-c\"]")]
        [InlineData("$.a[-1].b-c", "$.a[-1].[\"b-c\"]")]
        [InlineData("$.a[*].b.c-d", "$.a[*].b.[\"c-d\"]")]
        [InlineData("$.a[*].b-c.d", "$.a[*].@.[\"b-c\"].d")]
        [InlineData("$.a[@.x-y = 'q]-$.z'].b-c", "$.a[@.[\"x-y\"] = 'q]-$.z'].@.[\"b-c\"]")]
        [InlineData("$.a[@.b[0].c-d = 1].e", "$.a[@.b[0].[\"c-d\"] = 1].e")]
        [InlineData("UPPER($.a-b) + 'x\\y$.a-b'", "UPPER($.[\"a-b\"]) + 'x\\\\y$.a-b'")]
        [InlineData("$", "$")]
        [InlineData("$.a[ 0 ].b-c", "$.a[ 0 ].[\"b-c\"]")]
        [InlineData("$.a = 1", "$.a")]
        [InlineData("$.a>=1", "$.a")]
        [InlineData("$.a && $.b", "$.a")]
        [InlineData("$.a like 'x'", "$.a")]
        [InlineData("$.a, $.b", "$.a")]
        [InlineData("($.a + 1) = 2", "($.a + 1)")]
        [InlineData("UPPER ($.a) in $.b", "UPPER ($.a)")]
        [InlineData("$.a)", "$.a")]
        [InlineData("$.a != 1", "$.a")]
        [InlineData("$.a < 1", "$.a")]
        [InlineData("$.a<=1", "$.a")]
        [InlineData("$.a || $.b", "$.a")]
        [InlineData("$.a[*] $.b", "$.a[*]")]
        [InlineData("$.x[*].y $.b", "$.x[*].y")]
        [InlineData("UPPER($.s) 'x'", "UPPER($.s)")]
        [InlineData("$.a @.b", "$.a")]
        [InlineData("$.a [1]", "$.a")]
        [InlineData("$.a {x:1}", "$.a")]
        [InlineData("$ $.a", "$")]
        [InlineData("{x:$.a} $.b", "{x:$.a}")]
        [InlineData("{x:$.a}}", "{x:$.a}")]
        [InlineData("{x:$.a, y:$.b = 1}", "{x:$.a, y:$.b = 1}")]
        [InlineData("{a:$.a,b:{c:$.b}}", "{a:$.a,b:{c:$.b}}")]
        [InlineData("$.s + 'x' 'y'", "$.s + 'x'")]
        [InlineData("$.l[*]. name", "$.l[*]")]
        [InlineData("$.l[*].a .b", "$.l[*].a")]
        [InlineData("$.a-.", "$.[\"a-\"]")]
        [InlineData("$.l[*].[0]", "$.l[*]")]
        [InlineData("$.a[@.b = 1.5].c", "$.a[@.b = 1.5].c")]
        [InlineData("@ .a", "@")]
        [InlineData("$.l[0] .a", "$.l[0]")]
        [InlineData("$.d. a", "$.d")]
        [InlineData("{and:$.a[@.like = 'in or any']}", "{and:$.a[@.like = 'in or any']}")]
        [InlineData("$.a and $.b", "$.a")]
        [InlineData("$.l[@ > 1 && @ < 4]", "$.l[@ > 1  AND  @ < 4]")]
        [InlineData("$.l[@>4||@=1].x", "$.l[@>4 OR @=1].x")]
        [InlineData("$.l[(@.a=1||@.b>2)&&IS_NULL(@.c)].x", "$.l[(@.a=1 OR @.b>2) AND IS_NULL(@.c)].x")]
        [InlineData("$.l[@.a = 1 || @.b]", "$.l[@.a = 1  OR  @.b]")]
        [InlineData("$.l[(@.a) && @.b = 'x'].c", "$.l[(@.a)  AND  @.b = 'x'].c")]
        [InlineData("$.l[@.a = @.b && 1 < @.c]", "$.l[@.a = @.b  AND  1 < @.c]")]
        [InlineData("IIF($.a = 1, $.b, $.c)", "IIF($.a = 1, $.b, $.c)")]
        [InlineData("IIF(IS_NULL($.a), $.b, $.c)", "IIF(IS_NULL($.a), $.b, $.c)")]
        [InlineData("$.l[COUNT(@.m[@ != 1])>0&&@.b!=2]", "$.l[COUNT(@.m[@ != 1])>0 AND @.b!=2]")]
        [InlineData("$.l[@ = '&&']", "$.l[@ = '&&']")]
        [InlineData("$.x + .5", "$.x + 0.5")]
        [InlineData("$.x+.5-1.5", "$.x+0.5-1.5")]
        [InlineData("$.l[*].null", "$.l[*].@.null")]
        [InlineData("$.l[@.v > 1].True.x", "$.l[@.v > 1].@.True.x")]
        [InlineData("$.l[0].null", "$.l[0].null")]
        [InlineData("$.l[*].nullable", "$.l[*].nullable")]
        [InlineData("$.P[*][0]", "$.P[*].@[0]")]
        [InlineData("$.P[*][*].false", "$.P[*].@[*].@.false")]
        [InlineData("$.P[*].a[@.b = 1][0]", "$.P[*].a[@.b = 1].@[0]")]
        [InlineData("ITEMS($.l)[0]", "ITEMS($.l)")]
        [InlineData("UPPER($.s).b", "UPPER($.s)")]
        [InlineData("($.a)..a", "($.a)")]
        [InlineData("{x:$.a}[0]", "{x:$.a}")]
        [InlineData("[$.a, 2].b", "[$.a, 2]")]
        [InlineData("[$.a, 2][0]", "[$.a, 2]")]
        [InlineData("'x'.a", "'x'")]
        [InlineData("$.a (1)", "$.a")]
        [InlineData("$.a(1)", "$.a")]
        [InlineData("$.a + ($.b)", "$.a + ($.b)")]
        [InlineData("$.a;", "$.a")]
        [InlineData("$.a?", "$.a")]
        [InlineData("$.a:1", "$.a")]
        [InlineData("$.a'x'", "$.a")]
        [InlineData("LOWER($.s)$.a", "LOWER($.s)")]
        [InlineData("$.a+1.5(2)", "$.a+1.5")]
        [InlineData("$.a + 5.b", "$.a + 5")]
        [InlineData("$.a + 5 (1)", "$.a + 5")]
        [InlineData("$.l[0].a (1)", "$.l[0].a")]
        [InlineData("$.a * 2 % 3 / $.b", "$.a * 2 % 3 / $.b")]
        [InlineData("LPAD($.s, 5, '0')", "LPAD($.s, 5, '0')")]
        public void Expressions_keep_their_v4_meaning(string source, string expected)
        {
            var translated = ExpressionV7.Translate(source);

            translated.Should().Be(expected);
            var created = BsonExpression.Create(translated);
            BsonExpression.Create(created.Source).Source.Should().Be(created.Source, "the file stores the formatted source");
        }

        [Fact]
        public void Expressions_without_a_current_form_are_not_changed_silently()
        {
            Action translate = () => ExpressionV7.Translate("$.a.$");
            translate.Should().Throw<LiteException>();

            // a document without the field could not be inserted any more
            foreach (var source in new[] { "$.l[@.a && @.b]", "$.l[@.a = @.b || @.c]", "$.l[(@.a) && @.b = @.c]", "[$.a = 1, $.b && $.c, $.d = 7]", "IIF($.a, $.b, 1 = 1)", "$.l[LOWER(@.a) && @.b].c", "$.l[@.a && IS_NULL(@.b)]", "$.l[@.a && @.b > 2 * @.c]" })
            {
                translate = () => ExpressionV7.Translate(source);
                translate.Should().Throw<LiteException>().WithMessage("*is*a comparison*");
            }

            // v4 ends the filter at the dot, the current parser does not
            translate = () => ExpressionV7.Translate("$.l[@. a = 1]");
            translate.Should().Throw<LiteException>();

            // v4 indexes the whole document here, which only a damaged name leads to
            foreach (var source in new[] { "$. a", "$...a", "$.!" })
            {
                translate = () => ExpressionV7.Translate(source);
                translate.Should().Throw<LiteException>();
            }

            // the second minus must not become a comment
            ExpressionV7.Translate("$.a--1").Should().Be("$.[\"a--1\"]");
            ExpressionV7.Translate("$.a --1").Should().Be("$.a - -1");
        }

        [Fact]
        public void Index_with_two_minus_signs_keeps_its_meaning()
        {
            using var file = new Issue2823_Tests.V4File("names.db");

            // "$.n--1" would end in a comment
            var bytes = file.Source.ToArray();
            Encoding.ASCII.GetBytes("$n --1").CopyTo(bytes, Issue2823_Tests.FindAll(bytes, "$.n--1").Single());
            file.Write(bytes);

            using var db = file.Open();
            Indexes(db, "fields").Keys.Should().Contain("minus").And.Contain("text");
            foreach (var row in db.GetCollection("fields").FindAll().ToList()) Seek(db.GetCollection("fields"), "$.n - -1", row["n"].AsInt32 + 1, "minus").Should().Contain(row["_id"].AsInt32);
            db.GetCollection("fields").Count().Should().Be(3);
        }

        [Fact]
        public void Name_that_stays_the_same_is_not_reported_and_a_damaged_collection_is_reported_with_its_new_name()
        {
            using var file = new Issue2823_Tests.V4File("names.db");

            var bytes = file.Source.ToArray();
            // field and expression "2nd" => "_1x", which only needs its underscore
            foreach (var position in Issue2823_Tests.FindAll(bytes, "2nd").ToList()) Encoding.ASCII.GetBytes("_1x").CopyTo(bytes, position);
            // the page of "my-data": the length of its first index field
            var page = Issue2823_Tests.FindAll(bytes, "my-data").Select(x => x / 4096 * 4096).Single(x => bytes[x + 4] == 2);
            var field = Issue2823_Tests.FindAll(bytes, "_id=").First(x => x > page);
            bytes[field - 2] = 0x7f;
            bytes[field] = (byte)'x'; // one wrong value alone would be repaired
            file.Write(bytes);

            using var db = file.Open();
            Indexes(db, "fields").Keys.Should().Contain("_1x");
            Errors(db).Where(x => x["collection"] == "fields").Should().ContainSingle();

            // the documents are found without the list of indexes
            db.GetCollection("my_data").Count().Should().Be(1);
            db.GetCollection("my_data_2").Count().Should().Be(1);
            db.GetCollection("indexes").Count().Should().Be(1);
            Errors(db).Should().Contain(x => x["collection"] == "my_data_2" && x["message"].AsString.Contains("The page of collection `my-data` is damaged"));
            Errors(db).Should().OnlyContain(x => x["collection"] != "my-data");
        }

        [Fact]
        public void New_names_are_valid_and_unique()
        {
            var collections = NamesV7.GetCollections(new[] { "a-b", "a_b_2", "a.b", "A_B", "", "$x", "-", "9", "_9", "_chunks", "-Chunks" });
            collections.Values.Should().OnlyHaveUniqueItems(x => x.ToLowerInvariant()).And.OnlyContain(x => x.IsWord() && !x.StartsWith("$"));
            collections["a-b"].Should().Be("a_b_3");
            collections["A_B"].Should().Be("A_B");
            collections["_chunks"].Should().Be("_chunks");
            collections["-Chunks"].Should().Be("_Chunks_2");

            // the page of a collection can have the name that its damaged header entry lost
            NamesV7.GetCollections(new[] { "a-b" }, new Dictionary<string, string> { ["a-b"] = "a_b" })["a-b"].Should().Be("a_b");
            NamesV7.GetCollections(new[] { "a-b", "a_c" }, new Dictionary<string, string> { ["a-b"] = "a-b", ["a_c"] = "a_b" })["a-b"].Should().Be("a_b_2");

            var names = Enumerable.Range(0, 300).Select(x => new string('-', x) + new string('n', 40)).Concat(new[] { "", "-", "1", "_1", "id" }).ToList();
            var indexes = NamesV7.GetIndexes(names);
            indexes.Should().OnlyHaveUniqueItems().And.OnlyContain(x => x.IsWord() && x.Length <= 32 && x != "_id");
            indexes[299].Should().Be(new string('n', 28) + "_300");
        }

        [Theory]
        [InlineData("my-data", "my$data", "my_data")]
        [InlineData("2019", "$019", "_2019")]
        [InlineData("my-data", "my#data", "my_data")]
        public void Damaged_name_on_the_page_loses_no_collection(string name, string damaged, string expected)
        {
            var builder = new V7Builder();
            builder.Add(name, new BsonDocument { ["_id"] = 1 }, new BsonDocument { ["_id"] = 2 });
            builder.Build();
            Encoding.ASCII.GetBytes(damaged).CopyTo(builder[builder.CollectionPage(0)], 25 + 4);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result[expected].Should().HaveCount(2);
            result.Messages().Should().Contain($"Collection `{name}` was imported with the name `{expected}`");
        }

        [Fact]
        public void Lost_collection_is_not_reported_as_imported()
        {
            var builder = new V7Builder();
            builder.Add("my-data", new BsonDocument { ["_id"] = 1 });
            builder.Build();
            Array.Clear(builder[builder.CollectionPage(0)], 0, 4096);

            Issue2826_Fixture.UpgradeAny(builder.ToArray()).Messages().Should()
                .Contain("Collection `my-data` has the name `my_data` in this version. It is empty, because its page cannot be read")
                .And.NotContain(x => x.Contains("was imported"));
        }

        [Theory]
        [InlineData("LPAD($.f2020, 10, '0')", false)]
        [InlineData("LPAD($.a, 5, '0') + $.f2020 + 2020", false)]
        [InlineData("LOWER($.a) + 'match (x)'", false)]
        [InlineData("'it\\'s split (' + $.a", false)]
        [InlineData("$.[\"replace (x)\"]", false)]
        [InlineData("LPAD($.a, 1000, '0')", true)]
        [InlineData("UPPER(rpad (LPAD($.a, 5, ','), (1 + 90000), '0'))", true)]
        [InlineData("1-SPLIT($.a, 'x')", true)]
        [InlineData("LPAD($.a, 1e6, '0')", true)]
        [InlineData("LPAD($.a, 1.0000e6, '0')", true)]
        [InlineData("LPAD($.a, 999*999*2, '0')", true)]
        [InlineData("RPAD($.a, INT32('2000000'), '0')", true)]
        [InlineData("RPAD($.a, $.n, '0')", true)]
        [InlineData("RPAD($.a, 0010, '-')", false)]
        [InlineData("RPAD($.a, 99999999999, '-')", true)]
        [InlineData("FORMAT($.a, 'yyyy-MM-dd')", false)]
        [InlineData("format($.a, 'D8')", false)]
        [InlineData("LENGTH(FORMAT($.n,'D900000000'))", true)]
        [InlineData("FORMAT($.a, '}{0,900')", true)]
        [InlineData("FORMAT($.a, '00000')", false)]
        [InlineData("COUNT($.a[COUNT(@.b[@.items > 2])>0])", false)]
        [InlineData("COUNT($.a[COUNT(@.b[@.items > (2)])>0])", false)]
        [InlineData("FORMAT($.a, 'D9' + '00000')", true)]
        [InlineData("FIRST(MAP(ITEMS($.a) => @ + @))", true)]
        [InlineData("COUNT($.a[@.b[0].c[*] > 5 AND (@.d[@ > 1]) = 1])", false)]
        [InlineData("COUNT($.a[COUNT($.a[COUNT($.a[@>0])>0])>0])", true)]
        [InlineData("$.a[*].[\"x-y\"] IN (1, 2)", true)]
        [InlineData("COUNT($.a[COUNT($.b[*])>0])", true)]
        [InlineData("$.a[@.[\"x-y\"] = $.[\"the-max\"] AND @.t[0] = $.t[-1]].n", true)]
        [InlineData("$.a[(@.x = 1 OR @.y = 2) AND (@.z > $.max)].n", true)]
        [InlineData("$.a[(@.x = 1) AND LENGTH(@.y) = $.max].n", true)]
        [InlineData("$.a[@.x = $.b[*]].n", true)]
        [InlineData("$.a[@.x = [$.b]].n", true)]
        [InlineData("LPAD([$.a, {b:($.c)}][0], 999, '0')", false)]
        [InlineData("COUNT($.l[COUNT(@.l[@.l[-1] > 1]) > 0])", false)]
        [InlineData("COUNT($.a[COUNT($.a[COUNT($.a[*])>0])>0])", true)]
        [InlineData("COUNT($.a[COUNT($.a[COUNT(ITEMS($.a))>0])>0])", true)]
        [InlineData("COUNT($.a[COUNT(@.b[*])>0])", false)]
        [InlineData("JOIN($.a[*])", false)]
        [InlineData("JOIN($.a[*], ', ')", false)]
        [InlineData("JOIN($.a[*],JOIN($.a[*],'x'))", true)]
        [InlineData("{a:[$.b, 1]}", false)]
        [InlineData("[[[[$.a]]]]", true)]
        [InlineData("''+{a:''+{a:''+{a:''+{a:$.a}}}}", true)]
        [InlineData("STRING(ARRAY(STRING(ARRAY(STRING(ARRAY(STRING(ARRAY($.a))))))))", true)]
        [InlineData("\"\\u\"000\"+STRING(MATCH($.a,\"x\",\"y\"))", true)]
        public void Only_expressions_that_could_run_too_long_are_refused(string expression, bool isRefused)
        {
            (ExpressionGuardV7.FindReasonAgainst(expression) != null).Should().Be(isRefused);
        }

        [Fact]
        public void Name_that_only_the_page_of_a_collection_still_has_is_not_given_to_another_one()
        {
            using var file = new Issue2823_Tests.V4File("names.db");

            var bytes = file.Source.ToArray();
            bytes[Issue2823_Tests.FindAll(bytes, "my_data").First(x => x < 4096) + 6] = (byte)'3';
            file.Write(bytes);

            using var db = file.Open();
            db.GetCollection("my_dat3").FindAll().Single()["name"].AsString.Should().Be("my_data");
            db.GetCollection("my_data_2").FindAll().Single()["name"].AsString.Should().Be("my-data");
            db.CollectionExists("my_data").Should().BeFalse();
        }

        [Fact]
        public void Names_do_not_depend_on_the_case_or_on_the_culture()
        {
            NamesV7.GetCollections(new[] { "-chunks" })["-chunks"].Should().Be("_chunks_2");
            NamesV7.GetIndexes(new[] { "Name", "name" }).Should().Equal("Name", "name");
            NamesV7.GetIndexes(new[] { new string('1', 40) }).Should().Equal("_" + new string('1', 31));

            var culture = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
                NamesV7.GetIndexes(new[] { "Id" }).Should().Equal("Id");
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        }

        private static List<BsonDocument> Errors(ILiteDatabase db) => db.GetCollection("_rebuild_errors").FindAll().ToList();

        private static Dictionary<string, BsonDocument> Indexes(ILiteDatabase db, string collection) =>
            db.GetCollection("$indexes").FindAll().Where(x => x["collection"] == collection).ToDictionary(x => x["name"].AsString);

        private static int[] Seek(ILiteCollection<BsonDocument> collection, string expression, BsonValue value, params string[] index)
        {
            var query = collection.Query().Where(expression + " = @0", value);
            query.GetPlan()["index"]["name"].AsString.Should().BeOneOf(index);
            return query.ToEnumerable().Select(x => x["_id"].AsInt32).ToArray();
        }
    }
}
