using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// Query.And and Query.Or combine whole conditions, whatever text a condition has. An OR without parentheses
    /// lost all but its nearest part to an AND, so a filter found, and DeleteMany removed, other documents.
    /// </summary>
    public class QueryGrouping_Tests
    {
        public class Row
        {
            public int Id { get; set; }
            public int A { get; set; }
            public int B { get; set; }
        }

        private static readonly Row[] Rows = Enumerable.Range(0, 27)
            .Select(i => new Row { Id = i + 1, A = i % 3 + 1, B = i / 3 % 3 + 1 }).ToArray();

        private static BsonExpression Linq(System.Linq.Expressions.Expression<Func<Row, bool>> predicate) =>
            new BsonMapper().GetExpression(predicate);

        // Each condition with its meaning in C#.
        private static readonly Dictionary<string, (Func<BsonExpression> Create, Func<Row, bool> Model)> Conditions =
            new Dictionary<string, (Func<BsonExpression>, Func<Row, bool>)>
            {
                ["value"] = (() => "B = 1", x => x.B == 1),
                ["range"] = (() => "A BETWEEN 2 AND 3", x => x.A >= 2),
                ["or"] = (() => "A = 1 OR B = 2", x => x.A == 1 || x.B == 2),
                ["or of three"] = (() => "A = 1 OR B = 2 OR _id = 27", x => x.A == 1 || x.B == 2 || x.Id == 27),
                ["and"] = (() => "A = 2 AND B = 3", x => x.A == 2 && x.B == 3),
                ["and, then or"] = (() => "A = 2 AND B = 3 OR _id < 5", x => x.A == 2 && x.B == 3 || x.Id < 5),
                ["or, then and"] = (() => "_id < 5 OR A = 2 AND B = 3", x => x.Id < 5 || x.A == 2 && x.B == 3),
                ["or of a range"] = (() => "_id = 9 OR A BETWEEN 2 AND 3", x => x.Id == 9 || x.A >= 2),
                ["or in parentheses"] = (() => "(A = 1 OR B = 2)", x => x.A == 1 || x.B == 2),
                ["two groups"] = (() => "(A = 1 OR B = 2) OR (A = 3 OR B = 3)", x => x.A != 2 || x.B != 1),
                ["parameters"] = (() => BsonExpression.Create("A = @0 OR B = @1", 1, 2), x => x.A == 1 || x.B == 2),
                ["named parameters"] = (() => BsonExpression.Create("A = @x OR B = @y", new BsonDocument { ["x"] = 3, ["y"] = 1 }),
                    x => x.A == 3 || x.B == 1),
                ["linq"] = (() => Linq(x => x.A == 1 || x.B == 2), x => x.A == 1 || x.B == 2),
                ["composed or"] = (() => Query.Or("A = 1", "B = 2"), x => x.A == 1 || x.B == 2),
                ["composed and"] = (() => Query.And("A = 2", "B = 3 OR B = 1"), x => x.A == 2 && x.B != 2),
                ["helpers"] = (() => Query.Or(Query.EQ("A", 1), Query.Parameterized.GT("B", 2)), x => x.A == 1 || x.B > 2),
            };

        public static IEnumerable<object[]> Names() => Conditions.Keys.Select(x => new object[] { x });

        private static void Check(ILiteCollection<Row> rows, Func<BsonExpression> create, Func<Row, bool> model, string because)
        {
            var expected = Rows.Where(model).Select(x => x.Id).ToArray();

            rows.Find(create()).Select(x => x.Id).OrderBy(x => x).Should().Equal(expected, because);
            // The text says the same as the expression: it is what an index, a log or a user gets.
            var again = BsonExpression.Create((string)create(), create().Parameters);
            rows.Find(again).Select(x => x.Id).OrderBy(x => x).Should().Equal(expected, because + " (parsed again)");
        }

        [Theory]
        [MemberData(nameof(Names))]
        public void Two_conditions_keep_their_meaning_on_either_side(string name)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>("rows");
            rows.Insert(Rows);
            var (left, l) = Conditions[name];

            for (var indexed = 0; indexed < 2; indexed++)
            {
                foreach (var other in Conditions)
                {
                    var (right, r) = other.Value;
                    var both = $"{name} / {other.Key}";
                    Check(rows, () => Query.And(left(), right()), x => l(x) && r(x), "And: " + both);
                    Check(rows, () => Query.Or(left(), right()), x => l(x) || r(x), "Or: " + both);
                }
                rows.EnsureIndex(x => x.A);
                rows.EnsureIndex(x => x.B);
            }
        }

        [Fact]
        public void Three_and_more_conditions_keep_their_meaning()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>("rows");
            rows.Insert(Rows);
            var random = new Random(3);
            var all = Conditions.Values.ToArray();

            for (var i = 0; i < 150; i++)
            {
                var some = Enumerable.Range(0, random.Next(3, 6)).Select(_ => all[random.Next(all.Length)]).ToArray();
                BsonExpression[] Operands() => some.Select(x => x.Create()).ToArray();
                Check(rows, () => Query.And(Operands()), x => some.All(c => c.Model(x)), "And, case " + i);
                Check(rows, () => Query.Or(Operands()), x => some.Any(c => c.Model(x)), "Or, case " + i);
                Check(rows, () => Query.And(Query.Or(Operands().Skip(1).ToArray()), some[0].Create()),
                    x => some.Skip(1).Any(c => c.Model(x)) && some[0].Model(x), "nested, case " + i);
            }
        }

        [Fact]
        public void DeleteMany_and_UpdateMany_change_only_the_documents_of_both_conditions()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Row>("rows");
            rows.Insert(Rows);

            rows.Count(Query.And("A = 1 OR A = 2", "B = 1")).Should().Be(6);
            rows.UpdateMany("{ B: 9 }", Query.And("B = 2", "A = 1 OR A = 2")).Should().Be(6);
            rows.DeleteMany(Query.And("A = 1 OR A = 2", "B = 1")).Should().Be(6);

            rows.FindAll().Select(x => x.Id).Should().Equal(Rows.Where(x => x.A == 3 || x.B != 1).Select(x => x.Id));
            rows.Find("B = 9").Select(x => x.Id).Should().Equal(Rows.Where(x => x.A != 3 && x.B == 2).Select(x => x.Id));
        }

        [Theory]
        [InlineData("a = 1 OR b = 2", "c = 3", "(($.a=1 OR $.b=2) AND $.c=3)", "($.a=1 OR $.b=2 OR $.c=3)")]
        [InlineData("c = 3", "a = 1 OR b = 2", "($.c=3 AND ($.a=1 OR $.b=2))", "($.c=3 OR $.a=1 OR $.b=2)")]
        // These were right before and keep their text.
        [InlineData("(a = 1 OR b = 2)", "c = 3", "(($.a=1 OR $.b=2) AND $.c=3)", "(($.a=1 OR $.b=2) OR $.c=3)")]
        [InlineData("a = 1 AND b = 2", "c = 3", "($.a=1 AND $.b=2 AND $.c=3)", "($.a=1 AND $.b=2 OR $.c=3)")]
        [InlineData("a = 1", "b BETWEEN 1 AND 2", "($.a=1 AND $.b BETWEEN 1 AND 2)", "($.a=1 OR $.b BETWEEN 1 AND 2)")]
        public void Only_an_or_inside_an_and_gets_parentheses(string left, string right, string and, string or)
        {
            Query.And(left, right).Source.Should().Be(and);
            Query.Or(left, right).Source.Should().Be(or);
        }

        [Fact]
        public void The_sql_text_of_a_query_shows_what_it_means()
        {
            var query = new Query();
            query.Where.Add("a = 1 OR b = 2");
            query.ToSQL("c").Should().Contain("WHERE $.a=1 OR $.b=2");

            query.Where.Add("c = 3");
            query.ToSQL("c").Should().Contain("WHERE ($.a=1 OR $.b=2) AND $.c=3");

            var right = new Query();
            right.Where.Add("$.Tags ALL > 1");
            right.Where.Add("c = 3 OR b = 1");
            right.ToSQL("c").Should().Contain("WHERE $.Tags ALL>1 AND ($.c=3 OR $.b=1)");

            var vector = new Query { VectorField = "$.v", VectorTarget = new[] { 1f }, VectorMaxDistance = 1 };
            vector.Where.Add("a = 1 OR b = 2");
            vector.ToSQL("c").Should().Contain("WHERE ($.a=1 OR $.b=2) AND VECTOR_SIM(");
            vector.Where.Add("c = 3");
            vector.ToSQL("c").Should().Contain("WHERE (($.a=1 OR $.b=2) AND $.c=3) AND VECTOR_SIM(");
        }
    }
}
