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
            Refuses(db, "v", () => db.Execute("SELECT 1 = 2 AND 1 = @v"));
        }

        [Theory]
        [InlineData("SELECT $ FROM missing WHERE N = @v", "v")]
        [InlineData("SELECT $ FROM missing WHERE COUNT(MAP(L[*] => @ + @v)) = 1", "v")]
        [InlineData("SELECT $ FROM missing INCLUDE $.R[@v]", "v")]
        [InlineData("SELECT $ FROM rows INCLUDE $.R[@v]", "v")]
        [InlineData("SELECT @v FROM missing", "v")]
        [InlineData("SELECT $ FROM missing ORDER BY N + @v", "v")]
        [InlineData("SELECT { k: @key } FROM missing GROUP BY N + @v", "v")]
        [InlineData("SELECT { k: @key } FROM missing GROUP BY N HAVING COUNT(*) > @v", "v")]
        [InlineData("SELECT { k: @key, v: @v } FROM missing GROUP BY N", "v")]
        [InlineData("SELECT { k: @key } FROM missing GROUP BY N ORDER BY @v", "v")]
        [InlineData("SELECT @key FROM missing", "key")]
        [InlineData("SELECT $ FROM missing ORDER BY @key", "key")]
        [InlineData("SELECT { k: @key } FROM missing WHERE N = @key GROUP BY N", "key")]
        [InlineData("SELECT { k: @key } FROM missing GROUP BY @key", "key")]
        [InlineData("EXPLAIN SELECT $ FROM rows WHERE N = @v", "v")]
        public void A_clause_is_checked_without_a_document_that_reads_the_parameter(string sql, string name)
        {
            using var db = Open();

            // also on every use of a cached statement
            for (var i = 0; i < 4; i++) Refuses(db, name, () => db.Execute(sql));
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
            foreach (var filter in new[] { "N > @mni", "_id = @mni", "COUNT(MAP(L[*] => @ + @mni)) = 1" })
            {
                rows.Invoking(x => x.DeleteMany(filter)).Should().Throw<LiteException>();
                rows.Invoking(x => x.UpdateMany("{ N: 0 }", filter)).Should().Throw<LiteException>();
            }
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
                .Should().Throw<LiteException>().WithMessage("*'@q0_mni'*");
            var nested = LiteDB.Query.And("N > @mni", "N > 0", "N > 1", "N > 2");
            rows.Invoking(x => x.DeleteMany(nested)).Should().Throw<LiteException>().WithMessage("*'@q0_mni'*");
            rows.Invoking(x => x.DeleteMany(LiteDB.Query.And("N > @q_mni", "N > 0"))).Should().Throw<LiteException>().WithMessage("*'@q0_q_mni'*");
            rows.Count().Should().Be(3);
        }

        [Fact]
        public void The_text_of_a_composed_query_grows_with_its_operands_only()
        {
            var query = Enumerable.Range(0, 60).Select(x => BsonExpression.Create("@key != " + x + " AND 1 = @other")).Aggregate(LiteDB.Query.And);

            ((string)query).Length.Should().BeLessThan(60 * 50);
        }

        [Fact]
        public void The_key_of_a_group_needs_no_value()
        {
            using var db = Open();

            db.Execute("SELECT { k: @key, c: COUNT(*) } FROM rows GROUP BY N > 1 HAVING @key = true ORDER BY @key")
                .ToList().Should().ContainSingle().Which["c"].AsInt32.Should().Be(2);
            var values = new BsonDocument { ["v"] = 7 };
            var empty = db.Execute("SELECT { k: @KEY, c: COUNT(*), v: @v } FROM missing GROUP BY N", values).ToList().Should().ContainSingle().Subject;
            empty["k"].IsNull.Should().BeTrue();
            empty["v"].AsInt32.Should().Be(7);
            var select = BsonExpression.Create("{ k: @key, c: COUNT(*), v: @v }", values);
            using (var missing = db.GetCollection("missing").Query().GroupBy("N").Select(select).ExecuteReader()) missing.ToList().Should().ContainSingle();
            values.Keys.Should().Equal("v");

            var having = LiteDB.Query.And(LiteDB.Query.And("@key > 1", "COUNT(*) = 1"), "@key < 9");
            using (var nested = db.GetCollection("rows").Query().GroupBy("N").Having(having).Select("{ k: @key }").ExecuteReader())
                nested.ToList().Select(x => x["k"].AsInt32).Should().Equal(5);

            // a clause that was created without a parameter document gets one
            using (var unbound = db.GetCollection("rows").Query().GroupBy("N").Having(BsonExpression.Create("@key > 1", (BsonDocument)null)).Select("{ k: @key }").ExecuteReader())
                unbound.ToList().Select(x => x["k"].AsInt32).Should().Equal(5, 9);

            var composed = new Query { Select = "{ k: @key }", GroupBy = "N", Having = LiteDB.Query.And("@key > 1", "COUNT(*) = 1") };
            using var reader = db.GetCollection("rows").Query().GroupBy("N").Having(composed.Having).Select(composed.Select).ExecuteReader();
            reader.ToList().Select(x => x["k"].AsInt32).Should().Equal(5, 9);
        }

        [Fact]
        public void The_message_for_the_key_of_a_group_does_not_ask_for_a_value()
        {
            using var db = Open();

            db.Invoking(x => x.GetCollection<Row>("rows").Query().GroupBy(r => r.N).Where(g => g.Key > 1).Select(g => g.Key).ToList())
                .Should().Throw<LiteException>().WithMessage("*'@key' has no value*key of a group*");
            db.Invoking(x => x.GetCollection("rows").DeleteMany(LiteDB.Query.And("N = @key", "N > 0")))
                .Should().Throw<LiteException>().WithMessage("*'@key' has no value*Pass a value*");
        }

        [Theory]
        [InlineData("MAP($.L[*] => @ = @p)", "MAP($.L[*] => @ = @p) ANY = true")]
        [InlineData("COUNT(FILTER($.L[*] => @ = @p))", "COUNT(FILTER($.L[*] => @ = @p)) > 0")]
        public void An_index_with_a_parameter_does_not_answer_for_another_value(string index, string filter)
        {
            using var db = Open();
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 4, ["N"] = 0, ["L"] = new BsonArray { 7, BsonValue.Null } });
            rows.EnsureIndex("nulls", index).Should().BeTrue();

            BsonDocument With(BsonValue value) => new BsonDocument { ["p"] = value };
            int[] Ids(BsonValue value) => rows.Query().Where(filter, With(value)).Select("_id").ToEnumerable().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();

            Ids(1).Should().Equal(1);
            Ids(BsonValue.Null).Should().Equal(4);
            rows.Query().OrderBy(BsonExpression.Create("COUNT(FILTER($.L[*] => @ = @p))", With(3)), -1).First()["_id"].AsInt32.Should().Be(2);
            db.Execute("SELECT { k: @key, c: COUNT(*) } FROM rows GROUP BY COUNT(FILTER($.L[*] => @ = @p))", With(1))
                .ToList().Select(x => x["c"].AsInt32).Should().Equal(3, 1);
            rows.DeleteMany(filter, With(1)).Should().Be(1);
            rows.FindAll().Select(x => x["_id"].AsInt32).Should().Equal(2, 3, 4);
        }

        [Fact]
        public void An_index_that_only_names_the_current_item_is_still_used()
        {
            using var db = Open();
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("plus", "MAP($.L[*] => @ + 1)").Should().BeTrue();

            var query = rows.Query().Where("MAP($.L[*] => @ + 1) ANY = 4");
            query.GetPlan()["index"]["name"].AsString.Should().Be("plus");
            query.ToList().Select(x => x["_id"].AsInt32).Should().Equal(2);
        }

        [Fact]
        public void A_vector_search_refuses_parameters_in_its_field()
        {
            using var db = Open();
            var query = db.GetCollection("rows").Query();
            var field = BsonExpression.Create("COALESCE($.A, @p)", new BsonDocument { ["p"] = BsonValue.Null });

            query.Invoking(x => x.WhereNear(field, new[] { 1f, 2f }, 1)).Should().Throw<ArgumentException>().WithMessage("*cannot use parameters*");
            query.Invoking(x => x.TopKNear(field, new[] { 1f, 2f }, 1)).Should().Throw<ArgumentException>().WithMessage("*cannot use parameters*");
            query.Count().Should().Be(3);
            Refuses(db, "p", () => db.GetCollection("rows").Find(new Query { VectorField = field, VectorTarget = new[] { 1f, 2f }, Limit = 1 }).ToList());
        }

        [Fact]
        public void The_evaluator_over_stored_bytes_does_not_read_null_either()
        {
            BorrowedPredicateEvaluator.TryCreate(new[] { BsonExpression.Create("N > @p") }, out var evaluator).Should().BeTrue();
            using var values = new BorrowedValueBuffer(evaluator.SlotCount);
            values.Reset(evaluator.SlotCount);

            Assert.Throws<LiteException>(() => evaluator.TryEvaluate(values, Collation.Binary, out _));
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
            BsonExpression filter = null;
            Exception failure = null;
            // parsing needs more stack than the check may use
            Run(() => filter = BsonExpression.Create("N = @mni OR " + string.Join(" OR ", Enumerable.Range(0, 6000).Select(x => "N = " + x))), 64 * 1024 * 1024);
            filter.Should().NotBeNull();

            Run(() => failure = Assert.Throws<LiteException>(() => BsonExpression.RequireParameters(filter)), 256 * 1024);
            failure.Should().NotBeNull();

            void Run(Action action, int stack)
            {
                var thread = new System.Threading.Thread(() => action(), stack);
                thread.Start();
                thread.Join();
            }
        }
    }
}
