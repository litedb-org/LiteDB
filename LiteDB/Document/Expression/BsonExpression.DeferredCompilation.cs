using System;
using System.Threading;

namespace LiteDB
{
    public sealed partial class BsonExpression
    {
        private static BsonExpressionScalarDelegate CompileScalarWhenNeeded(BsonExpression expression,
            ExpressionContext context)
        {
            var sourceText = expression.ExactSource;
            if (expression.Type != BsonExpressionType.And && expression.Type != BsonExpressionType.Or)
                return _compiledCache.Add(sourceText, BsonExpressionCompiler.CompileScalar(expression.Expression, context));

            // Unexecuted predicates own their factory, outside the global cache.
            // Otherwise discarded composition prefixes retain entire parse trees.
            var compiled = new Lazy<BsonExpressionScalarDelegate>(() =>
            {
                var cached = _compiledCache.Get<BsonExpressionScalarDelegate>(sourceText);
                if (cached != null) return cached;
                return _compiledCache.Add(sourceText, BsonExpressionCompiler.CompileScalar(expression.Expression, context));
            }, LazyThreadSafetyMode.ExecutionAndPublication);
            return (source, root, current, collation, parameters) =>
                compiled.Value(source, root, current, collation, parameters);
        }
    }
}
