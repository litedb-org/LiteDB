using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Tests.Mapper;
using Xunit;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// Generated expressions behave as if every node were compiled when it is created, which is what happens
    /// with the compilation cache switched off.
    /// </summary>
    public class ExpressionDeferralParity_Tests
    {
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Generated_expressions_match_direct_compilation(int seed)
        {
            var documents = ExpressionTextGenerator.Documents().ToArray();
            var collations = ExpressionTextGenerator.Collations().ToArray();
            var generator = new ExpressionTextGenerator(seed);
            int values = 0, failures = 0;

            for (var i = 0; i < 400; i++)
            {
                var text = generator.Next();
                var parameters = generator.Parameters();
                var used = i % 20 == 0 ? collations : new[] { collations[i % collations.Length] };

                var actual = ExpressionOutcome.Describe(text, parameters, used, documents).ToArray();
                using var direct = new ExpressionDeferral_Tests.DirectCompilation();
                var expected = direct.Run(() => ExpressionOutcome.Describe(text, parameters, used, documents).ToArray());

                actual.Should().Equal(expected, "{0}: {1}", i, text);
                if (actual.Length > 2) values++;
                if (actual.Any(x => x.Contains("Exception"))) failures++;
            }

            values.Should().BeGreaterThan(300);
            failures.Should().BeGreaterThan(10);
        }

        [Fact]
        public void Every_literal_with_every_operator_matches_direct_compilation()
        {
            var documents = ExpressionTextGenerator.Documents().ToArray();
            var collations = ExpressionTextGenerator.Collations().ToArray();
            var parameters = new BsonDocument { ["value"] = "A" };
            var i = 0;

            foreach (var literal in ExpressionTextGenerator.Literals)
            {
                foreach (var operation in ExpressionTextGenerator.Comparisons.SelectMany(x => new[] { x, "ANY " + x, "ALL " + x }))
                {
                    var left = operation.StartsWith("A") ? "$.items[*]" : new[] { "$.s", "$.i", "@value" }[i % 3];
                    var text = $"{left} {operation} {literal}" + (operation.EndsWith("BETWEEN") ? " AND " + literal : "");
                    var used = new[] { collations[i++ % collations.Length] };

                    var actual = ExpressionOutcome.Describe(text, parameters, used, documents).ToArray();
                    using var direct = new ExpressionDeferral_Tests.DirectCompilation();
                    actual.Should().Equal(direct.Run(() => ExpressionOutcome.Describe(text, parameters, used, documents).ToArray()), text);

                    var expression = BsonExpression.Create(text, parameters);
                    ExpressionParity.AssertMetadata(expression, direct.Run(() => BsonExpression.Create(text, parameters)));
                }
            }
        }
    }
}
