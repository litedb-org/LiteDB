using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// A parameter without a value was read as null, so a misspelled name or the text of an expression with
    /// parameters selected, changed and deleted other documents #3273
    /// </summary>
    public class ParameterWithoutValue_Tests
    {
        public class Row
        {
            public int Id { get; set; }
            public string A { get; set; }
            public int N { get; set; }
        }

        private static LiteDatabase Open(bool index = false)
        {
            var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["A"] = "x", ["N"] = 1, ["L"] = new BsonArray { 1, 2 } });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["A"] = BsonValue.Null, ["N"] = 5, ["L"] = new BsonArray { 3 } });
            rows.Insert(new BsonDocument { ["_id"] = 3, ["A"] = "y", ["N"] = 9, ["L"] = new BsonArray() });
            if (index)
            {
                rows.EnsureIndex("A");
                rows.EnsureIndex("N");
            }
            return db;
        }

        private static string Content(LiteDatabase db) => JsonSerializer.Serialize(new BsonArray(db.GetCollection("rows").FindAll()));

        private static void Refuses(LiteDatabase db, string name, Action action)
        {
            var before = Content(db);

            action.Should().Throw<LiteException>().WithMessage($"*'@{name}'*").Which.ErrorCode.Should().Be(LiteException.INVALID_EXPRESSION_TYPE);

            Content(db).Should().Be(before);
        }

        [Theory]
        [InlineData("N > @mni", "mni")]
        [InlineData("N = @mni", "mni")]
        [InlineData("_id = @mni", "mni")]
        [InlineData("_id > @mni", "mni")]
        [InlineData("N > @min AND A = @mni", "mni")]
        [InlineData("N = 1 OR N > @mni", "mni")]
        [InlineData("N IN [1, @mni]", "mni")]
        [InlineData("N BETWEEN @min AND @mxa", "mxa")]
        [InlineData("UPPER(@mni) = null", "mni")]
        [InlineData("L[*] ANY = @mni", "mni")]
        [InlineData("COUNT(MAP(L[*] => @ + @mni)) = 1", "mni")]
        [InlineData("COUNT(FILTER(L[*] => @ != @mni)) = 1", "mni")]
        [InlineData("COUNT(L[@ != @mni]) = 1", "mni")]
        [InlineData("L[@mni] = 1", "mni")]
        [InlineData("COUNT(MAP(FILTER(L[*] => @ > 0) => @ + @mni)) = 1", "mni")]
        [InlineData("{ a: [@mni] } = { a: [null] }", "mni")]
        [InlineData("1 = 2 AND N > @mni", "mni")]
        public void Every_command_refuses_a_misspelled_parameter(string predicate, string name)
        {
            foreach (var index in new[] { false, true })
            {
                using var db = Open(index);
                var rows = db.GetCollection("rows");
                var values = new BsonDocument { ["min"] = 5 };

                Refuses(db, name, () => rows.DeleteMany(predicate, values));
                Refuses(db, name, () => rows.UpdateMany("{ N: 0 }", BsonExpression.Create(predicate, values)));
                Refuses(db, name, () => rows.Find(BsonExpression.Create(predicate, values)).ToList());
                Refuses(db, name, () => rows.Count(predicate, values));
                Refuses(db, name, () => rows.Exists(predicate, values));
                Refuses(db, name, () => rows.Query().Where(predicate, values).ForUpdate().ToList());
                Refuses(db, name, () => db.Execute("DELETE rows WHERE " + predicate, values));
                Refuses(db, name, () => db.Execute("UPDATE rows SET N = 0 WHERE " + predicate, values));
                Refuses(db, name, () => db.Execute("SELECT $ FROM rows WHERE " + predicate, values));
                Refuses(db, name, () => db.Execute("SELECT $ INTO other FROM rows WHERE " + predicate, values));
                db.CollectionExists("other").Should().BeFalse();
            }
        }

        [Fact]
        public void The_text_of_an_expression_with_parameters_is_refused()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");
            var value = "x";
            string created = BsonExpression.Create("A = @0", value);
            string linq = db.Mapper.GetExpression<Row, bool>(x => x.A == value);
            string vector = LiteDB.Query.EQ("A", new BsonVector(new[] { 1f, 2f }));

            Refuses(db, "0", () => rows.DeleteMany(created));
            Refuses(db, "p0", () => rows.DeleteMany(linq));
            Refuses(db, "__queryValue0", () => rows.DeleteMany(vector));
        }

        [Fact]
        public void Missing_arguments_and_a_missing_parameter_document_are_refused()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");

            Refuses(db, "0", () => rows.DeleteMany("N > @0"));
            Refuses(db, "1", () => rows.DeleteMany("N > @0 AND N < @1", 1));
            Refuses(db, "0", () => rows.DeleteMany("N > @0", (BsonDocument)null));
            Refuses(db, "0", () => db.Execute("DELETE rows WHERE N > @0"));
        }

        [Fact]
        public void Every_clause_is_checked()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");

            Refuses(db, "v", () => rows.UpdateMany("{ N: @v }", "A = 'x'"));
            Refuses(db, "v", () => db.Execute("UPDATE rows SET N = @v"));
            Refuses(db, "v", () => db.Execute("SELECT @v FROM rows"));
            Refuses(db, "v", () => db.Execute("SELECT @v").ToList());
            Refuses(db, "v", () => db.Execute("SELECT $ FROM rows ORDER BY N + @v"));
            Refuses(db, "v", () => db.Execute("SELECT { k: @key } FROM rows GROUP BY N + @v"));
            Refuses(db, "v", () => db.Execute("SELECT { k: @key } FROM rows GROUP BY N HAVING COUNT(*) > @v"));
            Refuses(db, "v", () => db.Execute("SELECT { k: @key, v: @v } FROM rows GROUP BY N"));
            Refuses(db, "key", () => db.Execute("SELECT @key FROM rows"));
            Refuses(db, "key", () => db.Execute("SELECT COUNT(*) FROM rows WHERE N = @key GROUP BY N"));
            // also without a document that would read the parameter, and on every use of a cached statement
            for (var i = 0; i < 4; i++) Refuses(db, "v", () => db.Execute("SELECT $ FROM missing WHERE N = @v"));
        }

        [Fact]
        public void A_refused_command_keeps_the_transaction_of_the_caller()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");

            db.BeginTrans().Should().BeTrue();
            rows.Delete(1);
            rows.Invoking(x => x.DeleteMany("N > @mni")).Should().Throw<LiteException>();
            rows.Invoking(x => x.UpdateMany("{ N: @v }", "N > 0")).Should().Throw<LiteException>();
            rows.Invoking(x => x.Find("N > @mni").ToList()).Should().Throw<LiteException>();
            rows.DeleteMany("N > @min", new BsonDocument { ["min"] = 5 }).Should().Be(1);
            db.Commit().Should().BeTrue();

            rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(2);
        }

        [Fact]
        public void An_explicit_null_stays_a_value()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");
            string none = null;

            rows.Count("A = @0", BsonValue.Null).Should().Be(1);
            rows.Count("A = @a", new BsonDocument { ["A"] = BsonValue.Null }).Should().Be(1);
            db.GetCollection<Row>("rows").Count(x => x.A == none).Should().Be(1);
            rows.DeleteMany("A = @0", new BsonValue[] { null }).Should().Be(1);
            rows.Count().Should().Be(2);
        }

        [Fact]
        public void A_value_that_is_set_after_parsing_counts()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");
            var filter = BsonExpression.Create("N > @min");

            Refuses(db, "min", () => rows.DeleteMany(filter));
            filter.Parameters["min"] = 5;
            rows.DeleteMany(filter).Should().Be(1);
        }

        [Fact]
        public void Evaluating_an_expression_directly_follows_the_same_rule()
        {
            var row = new BsonDocument { ["A"] = BsonValue.Null };

            row.Invoking(x => BsonExpression.Create("A = @0").ExecuteScalar(x)).Should().Throw<LiteException>().WithMessage("*'@0'*");
            row.Invoking(x => BsonExpression.Create("FILTER([1, 2] => @ > @0)").Execute(x).ToList()).Should().Throw<LiteException>().WithMessage("*'@0'*");
            BsonExpression.Create("A = @0", BsonValue.Null).ExecuteScalar(row).AsBoolean.Should().BeTrue();
        }

        [Fact]
        public void A_composed_query_names_the_parameter()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");

            rows.Invoking(x => x.DeleteMany(LiteDB.Query.And("N > @mni", LiteDB.Query.EQ("A", "y"))))
                .Should().Throw<LiteException>().WithMessage("*mni*");
            rows.Count().Should().Be(3);
        }

        [Fact]
        public void The_key_of_a_group_needs_no_value()
        {
            using var db = Open();

            db.Execute("SELECT { k: @key, c: COUNT(*) } FROM rows GROUP BY N > 1 HAVING @key = true ORDER BY @key")
                .ToList().Should().ContainSingle().Which["c"].AsInt32.Should().Be(2);
            db.Execute("SELECT { k: @key, c: COUNT(*) } FROM missing GROUP BY N")
                .ToList().Should().ContainSingle().Which["k"].IsNull.Should().BeTrue();

            var composed = new Query { Select = "{ k: @key }", GroupBy = "N", Having = LiteDB.Query.And("@key > 1", "COUNT(*) = 1") };
            using var reader = db.GetCollection("rows").Query().GroupBy("N").Having(composed.Having).Select(composed.Select).ExecuteReader();
            reader.ToList().Select(x => x["k"].AsInt32).Should().Equal(5, 9);
        }

        [Fact]
        public void An_index_that_released_versions_accepted_keeps_its_keys()
        {
            // 5.0.21 does not see the parameter inside MAP, and computes the keys with null
            const string expression = "MAP($.L[*] => @ = @p)";
            using var file = new TempFile();

            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["L"] = new BsonArray { 1, 2 } });
                rows.Insert(new BsonDocument { ["_id"] = 2, ["L"] = new BsonArray { 3 } });
                rows.EnsureIndex("nulls", expression).Should().BeTrue();
            }

            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 4, ["L"] = new BsonArray { 1, BsonValue.Null } });
                rows.Update(new BsonDocument { ["_id"] = 1, ["L"] = new BsonArray { BsonValue.Null } });
                rows.Delete(2).Should().BeTrue();
                db.Rebuild();
                rows.EnsureIndex("nulls", expression).Should().BeFalse();
                rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 4);
            }

            new CollectionIndex(1, 0, "nulls", expression, false)
                .GetKeys(new BsonDocument { ["L"] = new BsonArray { 1, BsonValue.Null } }, Collation.Binary)
                .Select(x => x.AsBoolean).Should().Equal(false, true);
        }

        [Fact]
        public void A_filter_with_many_terms_is_checked_without_recursion()
        {
            using var db = Open();
            var terms = string.Join(" OR ", Enumerable.Range(10, 1500).Select(x => "N = " + x));

            Refuses(db, "mni", () => db.GetCollection("rows").DeleteMany("N = @mni OR " + terms));
        }
    }
}
