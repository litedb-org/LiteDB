using System;
using System.Linq.Expressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// The cache of generated collections against direct translation, which reads neither cache. Refusals are part of
    /// the contract, so exceptions are compared by type and by text.
    /// </summary>
    public class GeneratedLinqCacheFuzz_Tests
    {
        private const int Shapes = 400;
        private const int ValueSeeds = 3;

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Cached_generated_translation_equals_direct_translation(bool enumAsInteger, bool reverse)
        {
            var mapper = Mapper(enumAsInteger);
            var direct = Mapper(enumAsInteger);
            int translated = 0, refused = 0;
            for (var i = 0; i < Shapes; i++)
            {
                var shapeSeed = reverse ? Shapes - 1 - i : i;
                for (var valueSeed = 0; valueSeed < ValueSeeds; valueSeed++)
                {
                    var query = new LinqCacheFuzzGenerator(shapeSeed, valueSeed).Build(shapeSeed % LinqCacheFuzzGenerator.Kinds);
                    // The same query twice: at least the second call can come from the cache.
                    for (var call = 0; call < 2; call++)
                    {
                        if (AssertParity(mapper, direct, query, $"shape seed {shapeSeed}, value seed {valueSeed}, call {call}: {query}")) translated++;
                        else refused++;
                    }
                }
            }
            translated.Should().BeGreaterThan(Shapes * ValueSeeds);
            refused.Should().BeGreaterThan(0);
            mapper.GeneratedLinqExpressionCacheCount.Should().BeGreaterThan(0);
            mapper.LinqExpressionCacheCount.Should().Be(0);
            direct.GeneratedLinqExpressionCacheCount.Should().Be(0);
        }

        private static bool AssertParity(BsonMapper mapper, BsonMapper direct, LambdaExpression query, string context)
        {
            var predicate = query.ReturnType == typeof(bool);
            var actual = Translate(mapper, query, predicate, out var actualError);
            BsonExpression expected;
            Exception expectedError;
            using (new DirectTranslationScope())
                expected = Translate(direct, query, predicate, out expectedError);

            using (new AssertionScope(context))
            {
                (actualError?.GetType()).Should().Be(expectedError?.GetType());
                (actualError?.Message).Should().Be(expectedError?.Message);
                if (actualError != null || expectedError != null) return false;
                ExpressionParity.AssertMetadata(actual, expected);
                actual.Parameters.ToString().Should().Be(expected.Parameters.ToString());
            }
            return true;
        }

        private static BsonMapper Mapper(bool enumAsInteger)
        {
            var mapper = new BsonMapper { EnumAsInteger = enumAsInteger };
            foreach (var type in new[] { typeof(FuzzRow), typeof(IFuzzContract), typeof(FuzzReference) })
                mapper.RegisterGeneratedEntityMapper(new BsonMapper().GetEntityMapper(type));
            return mapper;
        }

        private static BsonExpression Translate(BsonMapper mapper, LambdaExpression query, bool predicate, out Exception error)
        {
            error = null;
            try { return mapper.GetGeneratedExpression(query, predicate); }
            catch (Exception exception)
            {
                error = exception;
                return null;
            }
        }
    }
}
