using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;

namespace LiteDB
{
    public sealed partial class BsonExpression
    {
        /// <summary>
        /// The scalar delegate, compiled on first use. Later calls go straight to the compiled delegate.
        /// </summary>
        private BsonExpressionScalarDelegate ScalarFunction =>
            _function as BsonExpressionScalarDelegate ?? this.ResolveDeferredScalar();

        private BsonExpressionEnumerableDelegate EnumerableFunction => (BsonExpressionEnumerableDelegate)_function;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private BsonExpressionScalarDelegate ResolveDeferredScalar()
        {
            // Another thread may store the delegate at any time. All of them store the same one.
            if (!(_function is DeferredScalar deferred)) return (BsonExpressionScalarDelegate)_function;

            var compiled = deferred.GetOrCompile();
            _function = compiled;
            return compiled;
        }

        private static void CompileScalarWhenNeeded(BsonExpression expression, ExpressionContext context)
        {
            var function = BsonExpressionLiteral.TryCreate(expression.Expression) ??
                _compiledCache.Get<BsonExpressionScalarDelegate>(expression.Source);

            if (function != null)
            {
                expression._function = function;
            }
            // The planner answers most comparisons from an index and splits AND, so these are often never executed.
            else if (expression.IsPredicate || expression.Type == BsonExpressionType.And || expression.Type == BsonExpressionType.Or)
            {
                expression._function = new DeferredScalar(expression.Source, expression.Expression, context);
            }
            else
            {
                expression._function = _compiledCache.Add(expression.Source, BsonExpressionCompiler.CompileScalar(expression.Expression, context));
            }
        }

        /// <summary>
        /// Take over the function of an equal expression, compiled or not, instead of compiling another one.
        /// Copies of a deferred one share it, so one of them compiles for all.
        /// </summary>
        internal void ShareFunction(BsonExpression other) => _function = other._function;

        /// <summary>
        /// Compiles a scalar expression on its first execution. Until then it owns what it needs, outside the
        /// global cache, so discarded expressions keep nothing alive. It must never hold a BsonExpression: copies
        /// of this object live in caches, and a BsonExpression refers to the parameters of one caller.
        /// </summary>
        private sealed class DeferredScalar
        {
            private readonly string _source;
            private readonly bool _singleArgument;
            private Expression _body;
            private ExpressionContext _context;
            private BsonExpressionScalarDelegate _compiled;

            public DeferredScalar(string source, Expression body, ExpressionContext context)
            {
                _source = source;
                _singleArgument = BsonExpressionCompiler.UseSingleArgumentDelegates;
                _body = body;
                _context = context;
            }

            /// <summary>
            /// The compiled delegate. Only success is remembered: after a failure the next execution tries again.
            /// </summary>
            /// <remarks>
            /// It is always compiled from this expression. A delegate that was cached under the same Source since
            /// this object was created may belong to an expression that calls this one, or to one that only looks
            /// the same ("a ALL = 1" and "a[*] ALL = 1" have one Source).
            /// </remarks>
            public BsonExpressionScalarDelegate GetOrCompile()
            {
                var compiled = Volatile.Read(ref _compiled);
                if (compiled != null) return compiled;

                lock (this)
                {
                    if (_compiled != null) return _compiled;

                    compiled = BsonExpressionCompiler.CompileScalar(_body, _context, _singleArgument);
                    _compiledCache.Add(_source, compiled);

                    Volatile.Write(ref _compiled, compiled);
                    _body = null;
                    _context = null;
                    return compiled;
                }
            }

            public BsonValue Execute(IEnumerable<BsonDocument> source, BsonDocument root, BsonValue current, Collation collation, BsonDocument parameters)
            {
                return this.GetOrCompile()(source, root, current, collation, parameters);
            }
        }
    }
}
