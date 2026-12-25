using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// Predicates that the optimizer builds from the operands of another one: they keep the operands' functions, and
    /// they select what the filter means, as computed by a model that does not use LiteDB expressions.
    /// </summary>
    public class RebuiltPredicate_Tests
    {
        private const int CasesPerSeed = 60;

        [Theory]
        [InlineData("AND")]
        [InlineData("OR")]
        public void A_rebuilt_predicate_takes_over_the_functions_of_its_operands(string operation)
        {
            var original = BsonExpression.Create($"(a = 1 OR a = 9301) {operation} (c = 1 AND c < 9301)");
            var rebuilt = BsonExpressionFactory.RebuildLogical(original, original.Left, original.Right);

            rebuilt.Source.Should().Be("(" + original.Source + ")");
            SharesFunction(rebuilt.Left, original.Left).Should().BeTrue();
            SharesFunction(rebuilt.Right, original.Right).Should().BeTrue();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_operand_that_gets_parentheses_takes_over_the_function_too(bool left)
        {
            var original = BsonExpression.Create("(a = 1 OR a = 9303) AND (c = 1 OR c = 9303)");
            var or = BsonExpression.Create("a = 2 OR c = 9304");
            var rebuilt = BsonExpressionFactory.RebuildLogical(original, left ? or : original.Left, left ? original.Right : or);

            var operand = left ? rebuilt.Left : rebuilt.Right;
            operand.Source.Should().Be("(" + or.Source + ")");
            SharesFunction(operand, or).Should().BeTrue();
        }

        [Fact]
        public void A_normalized_contains_takes_over_the_function_of_its_path()
        {
            var original = BsonExpression.Create("[1, 9302] ANY = a");
            // The operand's text leaves the cache, so compiling it again would wrap the first function.
            var cache = (CompiledExpressionCache)typeof(BsonExpression)
                .GetField("_compiledCache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            BsonExpressionScalarDelegate other = (source, root, current, collation, values) => BsonValue.Null;
            for (var i = 0; cache.Get<BsonExpressionScalarDelegate>(original.Right.Source) != null; i++)
            {
                i.Should().BeLessThan(1000000);
                cache.Add("evict-3198-" + i, other);
            }

            var normalized = BsonExpressionFactory.NormalizeContains(original);

            normalized.Type.Should().Be(BsonExpressionType.In);
            SharesFunction(normalized.Left, original.Right).Should().BeTrue();
            normalized.ExecuteScalar(new BsonDocument { ["a"] = 1 }).AsBoolean.Should().BeTrue();
            normalized.ExecuteScalar(new BsonDocument { ["a"] = 2 }).AsBoolean.Should().BeFalse();
        }

        [Theory]
        [InlineData(1, false)]
        [InlineData(2, true)]
        public void Random_filters_select_what_the_model_selects(int seed, bool indexed)
        {
            using var db = Issue3198_Tests.CreateRows();
            var collection = db.GetCollection("rows");
            var rows = Issue3198_Tests.Rows().ToArray();
            if (indexed)
            {
                collection.EnsureIndex("a");
                collection.EnsureIndex("c");
            }
            var parameters = new BsonDocument { ["t"] = true, ["f"] = false, ["one"] = 1 };
            var generator = new FilterGenerator(seed);
            var selective = 0;

            try
            {
                for (var i = 0; i < CasesPerSeed; i++)
                {
                    var (text, model) = generator.Logical(3);
                    var expected = rows.Where(model).Select(x => x.Id).ToArray();
                    if (expected.Length > 0 && expected.Length < rows.Length) selective++;

                    // The first run compiles, the second finds functions in the cache, the third uses no cache.
                    for (var run = 0; run < 3; run++)
                    {
                        BsonExpression.DisableCompilationCache = run == 2;
                        collection.Find(BsonExpression.Create(text, parameters)).Select(x => x["_id"].AsInt32)
                            .OrderBy(x => x).Should().Equal(expected, "seed {0}, case {1}, run {2}: {3}", seed, i, run, text);
                    }
                    BsonExpression.DisableCompilationCache = false;
                    var expression = BsonExpression.Create(text, parameters);
                    collection.FindAll().Where(x => expression.ExecuteScalar(x).AsBoolean).Select(x => x["_id"].AsInt32)
                        .Should().Equal(expected, "without the optimizer: {0}", text);
                }
            }
            finally
            {
                BsonExpression.DisableCompilationCache = false;
            }

            selective.Should().BeGreaterThan(CasesPerSeed / 3, "filters that select all or nothing prove little");
        }

        private static bool SharesFunction(BsonExpression copy, BsonExpression original) =>
            !ReferenceEquals(copy, original) && copy.HasFunctionOf(original);

        /// <summary>
        /// Writes a filter as text and, next to it, the same condition as C#.
        /// </summary>
        private sealed class FilterGenerator
        {
            private readonly Random _random;
            private int _unique;

            public FilterGenerator(int seed)
            {
                _random = new Random(seed);
                // Numbers no row has. They give most filters a text that was never compiled before.
                _unique = seed * 1000000;
            }

            public (string, Func<Issue3198_Tests.Row, bool>) Logical(int depth)
            {
                var (left, l) = Operand(depth - 1);
                var (right, r) = Operand(depth - 1);
                if (_random.Next(4) == 0)
                {
                    var (last, z) = Operand(depth - 1);
                    // AND binds stronger than OR.
                    switch (_random.Next(4))
                    {
                        case 0: return ($"({left} AND {right} AND {last})", x => l(x) && r(x) && z(x));
                        case 1: return ($"({left} OR {right} OR {last})", x => l(x) || r(x) || z(x));
                        case 2: return ($"({left} AND {right} OR {last})", x => (l(x) && r(x)) || z(x));
                        default: return ($"({left} OR {right} AND {last})", x => l(x) || (r(x) && z(x)));
                    }
                }
                if (_random.Next(2) == 0) return ($"({left} AND {right})", x => l(x) && r(x));
                return ($"({left} OR {right})", x => l(x) || r(x));
            }

            private (string, Func<Issue3198_Tests.Row, bool>) Operand(int depth)
            {
                var kind = _random.Next(10);
                if (kind < 2) return Constant();
                if (depth == 0 || kind < 5) return Condition();
                var (text, model) = Logical(depth);
                if (kind == 5) return ($"({text} = true)", model);
                if (kind == 6) return ($"({text} != false)", model);
                if (kind == 7) return ($"({text} = false)", x => !model(x));
                return (text, model);
            }

            private (string, Func<Issue3198_Tests.Row, bool>) Constant()
            {
                switch (_random.Next(6))
                {
                    case 0: return ("true", x => true);
                    case 1: return ("false", x => false);
                    case 2: return ("1 = 1", x => true);
                    case 3: return ("@one = 2", x => false);
                    case 4: return ("@t", x => true);
                    default: return ("@f", x => false);
                }
            }

            private (string, Func<Issue3198_Tests.Row, bool>) Condition()
            {
                var n = _random.Next(5);
                var none = ++_unique;
                switch (_random.Next(6))
                {
                    case 0: return ($"(a = {n} OR a = {none})", x => x.A == n);
                    case 1: return ($"(LENGTH(b) = {n} OR a = {none})", x => x.B.Length == n);
                    case 2: return ($"(a >= {n} AND a < {none})", x => x.A >= n);
                    case 3: return ($"c = {n % 2}", x => x.C == n % 2);
                    case 4: return ($"[{n}, {none}] ANY = a", x => x.A == n);
                    default: return ($"a IN [{n}, 2, {none}]", x => x.A == n || x.A == 2);
                }
            }
        }
    }
}
