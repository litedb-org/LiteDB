using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// ExactSource identifies an expression: it parses back to the same one, and two expressions with another meaning
    /// never share it. The expected results come from a model that does not use LiteDB expressions.
    /// </summary>
    public class ExactSource_Tests
    {
        [Theory]
        [InlineData("$.a ALL = 1", "$.a[*] ALL=1", "$.a ALL=1")]
        [InlineData("$.a[*] ALL = 1", "$.a[*] ALL=1", "$.a[*] ALL=1")]
        [InlineData("a.b ANY IN [1]", "$.a.b[*] ANY IN [1]", "$.a.b ANY IN [1]")]
        [InlineData("a[0] ANY = 1", "$.a[0][*] ANY=1", "$.a[0] ANY=1")]
        [InlineData("a[@.b ALL = 1] ANY = 1", "$.a[@.b[*] ALL=1] ANY=1", "$.a[@.b ALL=1] ANY=1")]
        [InlineData("MAP(a => @.b)", "MAP($.a[*]=>@.b)", "MAP($.a=>@.b)")]
        [InlineData("SORT(a => @, 'desc')", "SORT($.a[*]=>@,\"desc\")", "SORT($.a=>@,\"desc\")")]
        [InlineData("$.a[*].b", "MAP($.a[*]=>@.b)", "MAP($.a[*]=>@.b)")]
        [InlineData("ITEMS(a) ANY = 1", "ITEMS($.a) ANY=1", "ITEMS($.a) ANY=1")]
        [InlineData("UPPER(a) ANY = 'X'", "ITEMS(UPPER($.a)) ANY=\"X\"", "ITEMS(UPPER($.a)) ANY=\"X\"")]
        [InlineData("a BETWEEN 1 AND 2", "$.a BETWEEN 1 AND 2", "$.a BETWEEN 1 AND 2")]
        [InlineData("a ANY BETWEEN 1 AND 2", "$.a[*] ANY BETWEEN 1 AND 2", "$.a ANY BETWEEN 1 AND 2")]
        [InlineData("a - -1", "$.a--1", "$.a- -1")]
        [InlineData("a - 1 - -2.5", "$.a-1--2.5", "$.a-1- -2.5")]
        [InlineData("COUNT(a)", "COUNT($.a)", "COUNT($.a)")]
        [InlineData("a = 1 AND b.c LIKE 'x%'", "$.a=1 AND $.b.c LIKE \"x%\"", "$.a=1 AND $.b.c LIKE \"x%\"")]
        public void Both_texts_of_an_expression(string text, string source, string exact)
        {
            var expression = BsonExpression.Create(text);

            expression.Source.Should().Be(source);
            expression.ExactSource.Should().Be(exact);
            expression.IsSourceExact.Should().Be(source == exact);
            expression.Bind(new BsonDocument()).ExactSource.Should().Be(exact);
            BsonExpression.Create(exact).ExactSource.Should().Be(exact);
            BsonExpression.Create(exact).Source.Should().Be(source);
        }

        [Theory]
        [InlineData("a ALL BETWEEN 1 AND c ANY = 2")]
        [InlineData("a BETWEEN 1 AND c + 1")]
        [InlineData("a ANY BETWEEN 1 AND c BETWEEN 2 AND 3")]
        public void An_operator_on_a_range_is_written_as_it_was_read(string text)
        {
            var exact = BsonExpression.Create(text).ExactSource;

            BsonExpression.Create(exact).ExactSource.Should().Be(exact);
            exact.Should().Be(text.Replace(" = ", "=").Replace(" + ", "+").Replace("a ", "$.a ").Replace("c", "$.c"));
        }

        [Fact]
        public void A_condition_that_linq_compares_keeps_its_parentheses()
        {
            var mapper = new BsonMapper();
            var ids = new[] { 1, 2 };
            foreach (var (condition, exact, source) in new (System.Linq.Expressions.Expression<Func<LinqRow, bool>>, string, string)[]
            {
                (x => x.T.Contains(x.A) == x.L.Contains(x.A), "(($.T ANY=$.A)=($.L ANY=$.A))", "($.T[*] ANY=$.A=$.L[*] ANY=$.A)"),
                (x => x.T.Contains(x.A) == x.B, "(($.T ANY=$.A)=$.B)", "($.T[*] ANY=$.A=$.B)"),
                (x => x.B == !x.T.Contains(1), "($.B=(($.T ANY=@p0)=false))", "($.B=($.T[*] ANY=@p0)=false)"),
                (x => ids.Contains(x.A) == x.B, "((ITEMS(@p0) ANY=$.A)=$.B)", "(ITEMS(@p0) ANY=$.A=$.B)"),
                (x => x.B == ids.Contains(x.A), "($.B=(ITEMS(@p0) ANY=$.A))", "($.B=ITEMS(@p0) ANY=$.A)")
            })
            {
                var expression = mapper.GetExpression(condition);
                expression.ExactSource.Should().Be(exact);
                expression.Source.Should().Be(source, "the public text does not change");
                BsonExpression.Create(exact, expression.Parameters).ExactSource.Should().Be(exact);
            }

            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<LinqRow>("rows");
            rows.Insert(new LinqRow { Id = 1, A = 5, B = false, T = new[] { 1 }, L = new[] { 1 } });
            rows.Insert(new LinqRow { Id = 2, A = 1, B = true, T = new[] { 1 }, L = new[] { 1 } });
            rows.Insert(new LinqRow { Id = 3, A = 1, B = true, T = new[] { 1 }, L = new[] { 2 } });
            var both = mapper.GetExpression<LinqRow, bool>(x => x.T.Contains(x.A) == x.L.Contains(x.A));
            rows.Find(Query.And(both, "_id > 0")).Select(x => x.Id).Should().BeEquivalentTo(new[] { 1, 2 });
            rows.EnsureIndex("both", x => x.T.Contains(x.A) == x.L.Contains(x.A)).Should().BeTrue();
            var sorted = rows.Query().OrderBy(both).ToArray();
            sorted[0].Id.Should().Be(3);

            // An index on the condition itself serves the comparison.
            rows.EnsureIndex("own", x => x.T.Contains(x.A)).Should().BeTrue();
            var no = false;
            var compared = rows.Query().Where(x => x.T.Contains(x.A) == no);
            compared.GetPlan()["index"]["name"].AsString.Should().Be("own");
            compared.ToEnumerable().Single().Id.Should().Be(1);

            // The optimizer turns this into `(T ANY = A) IN [..]`.
            var wanted = new[] { true };
            rows.Find(BsonExpression.Create("$.T ANY = $.A IN ARRAY(ITEMS(@p0))", new BsonDocument { ["p0"] = new BsonArray { true } }))
                .Should().BeEmpty("the text without parentheses is another filter");
            var contains = rows.Query().Where(x => wanted.Contains(x.T.Contains(x.A)));
            contains.ToEnumerable().Select(x => x.Id).Should().BeEquivalentTo(new[] { 2, 3 });
            foreach (var cached in new[] { false, true })
                BsonExpressionFactory.NormalizeContains(mapper.GetExpression<LinqRow, bool>(x => wanted.Contains(x.T.Contains(x.A))))
                    .ExactSource.Should().Be("($.T ANY=$.A) IN ARRAY(ITEMS(@p0))", "translated from the cache: {0}", cached);

            // The text without parentheses is another filter, whichever of the two runs first.
            rows.Count("$.T ANY = $.A = $.B").Should().Be(0);
            rows.Count(x => x.T.Contains(x.A) == x.B).Should().Be(3);
            rows.Count("$.T ANY = $.A = $.B").Should().Be(0);
        }

        [Fact]
        public void A_member_of_a_filtered_item_keeps_the_form()
        {
            var mapper = new BsonMapper();
            mapper.GetExpression<LinqRow, string>(x => x.Rows.First(r => r.Name == "a").Name).ExactSource
                .Should().Be("FIRST(FILTER($.Rows=>(@.Name=@p0))).Name");
            mapper.GetExpression<LinqRow, int>(x => x.Rows.First(r => r.Name == "a").T[0]).ExactSource
                .Should().Be("FIRST(FILTER($.Rows=>(@.Name=@p0))).T[0]");
        }

        public class LinqRow
        {
            public int Id { get; set; }
            public int A { get; set; }
            public bool B { get; set; }
            public string Name { get; set; }
            public int[] T { get; set; }
            public int[] L { get; set; }
            public LinqRow[] Rows { get; set; }
        }

        [Theory]
        [InlineData("1 BETWEEN 1 AND COUNT(MAP($.Tags => 770{0}))", "1 BETWEEN 1 AND COUNT(MAP($.Tags[*] => 770{0}))")]
        [InlineData("1 BETWEEN 1 AND COUNT(FILTER([770{0}] => @ ANY = 770{0}))", "1 BETWEEN 1 AND COUNT(FILTER([770{0}] => @[*] ANY = 770{0}))")]
        public void The_end_of_a_range_keeps_its_form(string converted, string items)
        {
            foreach (var convertedFirst in new[] { true, false })
                foreach (var isConverted in new[] { convertedFirst, !convertedFirst })
                    BsonExpression.Create(string.Format(isConverted ? converted : items, convertedFirst ? 1 : 2))
                        .ExecuteScalar(new BsonDocument()).AsBoolean.Should().Be(isConverted);
        }

        [Fact]
        public void A_converted_operand_says_what_it_does()
        {
            var missing = new BsonDocument();
            var left = BsonExpression.Create("$.a ALL = 1").Left;

            left.Source.Should().Be("$.a[*]");
            left.ExactSource.Should().Be("ITEMS($.a)");
            left.Execute(missing).Should().Equal(BsonValue.Null);
            BsonExpression.Create("$.a[*] ALL = 1").Left.Execute(missing).Should().BeEmpty();
            BsonExpression.Create("ITEMS($.a)").Execute(missing).Should().Equal(BsonValue.Null);
        }

        [Theory]
        [InlineData(1, true)]
        [InlineData(2, true)]
        [InlineData(3, false)]
        [InlineData(4, false)]
        public void Random_expressions_mean_what_the_model_says(int seed, bool implicitFirst)
        {
            var generator = new Generator(seed);
            var documents = Issue3192_Tests.Documents().ToArray();
            var different = 0;

            for (var i = 0; i < 100; i++)
            {
                // The same expression twice, with other forms of the path: before the fix they shared one delegate.
                var (shape, model) = generator.Condition(3);
                var forms = new[] { implicitFirst, !implicitFirst };

                var results = new List<string>();
                foreach (var isImplicit in forms.Concat(forms))
                {
                    var text = Generator.Write(shape, isImplicit);
                    var expected = documents.Select(x => model(x, isImplicit)).ToArray();
                    var expression = BsonExpression.Create(text);

                    documents.Select(x => expression.ExecuteScalar(x).AsBoolean).Should().Equal(expected, "seed {0}, case {1}: {2}", seed, i, text);
                    results.Add(string.Join(",", expected));

                    Issue3192_Tests.WithoutCache(() =>
                    {
                        var again = BsonExpression.Create(expression.ExactSource);
                        again.ExactSource.Should().Be(expression.ExactSource);
                        again.Source.Should().Be(expression.Source);
                        return documents.Select(x => again.ExecuteScalar(x).AsBoolean).ToArray();
                    }).Should().Equal(expected, "parsed again without the cache: {0}", expression.ExactSource);
                }
                if (results.Distinct().Count() > 1) different++;
            }

            different.Should().BeGreaterThan(20, "forms with equal results prove little");
        }

        /// <summary>
        /// Writes conditions on Tags with a mark for each path, and next to it the same condition as C#. All marks of one
        /// case get the same form.
        /// </summary>
        private sealed class Generator
        {
            private const string Path = "<path>";
            private readonly Random _random;
            private int _unique;

            public Generator(int seed)
            {
                _random = new Random(seed);
                _unique = 1000000 * seed + 500000000;
            }

            public static string Write(string shape, bool isImplicit) => shape.Replace(Path, isImplicit ? "$.Tags" : "$.Tags[*]");

            public (string, Func<BsonDocument, bool, bool>) Condition(int depth)
            {
                if (depth > 0 && _random.Next(3) > 0)
                {
                    var (left, l) = Condition(depth - 1);
                    var (right, r) = Condition(depth - 1);
                    switch (_random.Next(7))
                    {
                        case 0: return ($"({left} AND {right})", (x, f) => l(x, f) && r(x, f));
                        case 1: return ($"({left} OR {right})", (x, f) => l(x, f) || r(x, f));
                        case 2: return ($"(IIF({left}, {right}, false) = true)", (x, f) => l(x, f) && r(x, f));
                        case 3: return ($"([{left}, {right}] = [true, false])", (x, f) => l(x, f) && !r(x, f));
                        case 4: return ($"({{ a: {left}, b: {right} }} = {{ a: true, b: true }})", (x, f) => l(x, f) && r(x, f));
                        case 5: return ($"(FILTER([1, 2] => {left}) ANY = 1)", (x, f) => l(x, f));
                        default: return ($"(({left}) != {right})", (x, f) => l(x, f) != r(x, f));
                    }
                }

                var n = _random.Next(4);
                var unique = ++_unique;
                Func<BsonValue, bool> greater = v => v.IsNumber && v.AsInt32 > n;
                switch (_random.Next(5))
                {
                    case 0: return ($"({Path} ALL > {n} AND $._id < {unique})", (x, f) => Items(x, f).All(greater));
                    case 1: return ($"({Path} ANY > {n} AND $._id < {unique})", (x, f) => Items(x, f).Any(greater));
                    case 2: return ($"(COUNT(MAP({Path} => {unique})) = {n})", (x, f) => Items(x, f).Count() == n);
                    case 3: return ($"(COUNT(FILTER({Path} => @ != {unique})) > {n})", (x, f) => Items(x, f).Count() > n);
                    default: return ($"({Path} ALL IN [{n}, 5, {unique}])", (x, f) => Items(x, f).All(v => v.IsNumber && (v.AsInt32 == n || v.AsInt32 == 5)));
                }
            }

            private static IEnumerable<BsonValue> Items(BsonDocument document, bool isImplicit) =>
                isImplicit ? Issue3192_Tests.Implicit(document) : Issue3192_Tests.Explicit(document);
        }
    }
}
