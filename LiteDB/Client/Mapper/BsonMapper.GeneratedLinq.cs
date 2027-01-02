using System;
using System.Linq.Expressions;
using System.Threading;

namespace LiteDB
{
    public partial class BsonMapper
    {
        // Generated and runtime translations read different entity maps and convert captured values differently,
        // so they never share a template. Created on first use: most mappers never query a generated collection.
        private LinqExpressionCache _generatedLinqExpressionCache;
        internal int GeneratedLinqExpressionCacheCount => Volatile.Read(ref _generatedLinqExpressionCache)?.Count ?? 0;

        internal BsonExpression GetGeneratedIndexExpression<T, K>(Expression<Func<T, K>> predicate)
        {
            return this.GetGeneratedExpression(predicate, false);
        }

        internal BsonExpression GetGeneratedExpression<T, K>(Expression<Func<T, K>> expression)
        {
            return this.GetGeneratedExpression(expression, typeof(K) == typeof(bool));
        }

        internal BsonExpression GetGeneratedExpression(Expression expression, bool ensurePredicate)
        {
            if (expression == null) throw new ArgumentNullException(nameof(expression));

            // Anything but a lambda is refused by the translator itself.
            if (!(expression is LambdaExpression lambda))
                return new LinqExpressionTranslator(this, expression, useGeneratedMappers: true).Resolve(ensurePredicate);

            var cache = Volatile.Read(ref _generatedLinqExpressionCache);
            if (cache == null)
            {
                Interlocked.CompareExchange(ref _generatedLinqExpressionCache, new LinqExpressionCache(generated: true), null);
                cache = _generatedLinqExpressionCache;
            }
            return cache.Resolve(this, lambda, ensurePredicate);
        }
    }
}
