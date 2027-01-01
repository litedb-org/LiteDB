using System;
using System.Collections.Generic;
using System.Linq.Expressions;

namespace LiteDB
{
    public sealed partial class BsonExpression
    {
        /// <summary>
        /// The parameters of stored index expressions. Released versions accepted an index whose MAP, FILTER or SORT
        /// uses a parameter, which was null for every key. Those indexes must go on producing the same keys.
        /// </summary>
        internal static readonly BsonDocument IndexParameters = new BsonDocument();

        /// <summary>
        /// Refuse an expression that uses a parameter without a value, before anything runs: read as null, it would
        /// select other documents. An explicit null is a value. The engine sets the key of a group itself.
        /// </summary>
        internal static void RequireParameters(BsonExpression expression, bool hasGroupKey = false)
        {
            if (expression?.Expression == null) return;

            new ParameterCheck(expression, hasGroupKey).Run();
        }

        /// <summary>
        /// Visits with a list of its own instead of recursion, because a filter can have thousands of terms.
        /// </summary>
        private sealed class ParameterCheck : ExpressionVisitor
        {
            private readonly Stack<Expression> _pending = new Stack<Expression>();
            private readonly BsonExpression _expression;
            private readonly bool _hasGroupKey;

            public ParameterCheck(BsonExpression expression, bool hasGroupKey)
            {
                _expression = expression;
                _hasGroupKey = hasGroupKey;
            }

            public void Run()
            {
                _pending.Push(_expression.Expression);

                while (_pending.Count > 0) base.Visit(_pending.Pop());
            }

            public override Expression Visit(Expression node)
            {
                if (node != null) _pending.Push(node);

                return node;
            }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method == BsonExpressionFactory._parameterPathMethod &&
                    node.Arguments[1] is ConstantExpression constant && constant.Value is string name &&
                    name.Length > 0 && !this.HasValue(name))
                {
                    throw LiteException.ParameterWithoutValue(name, _expression);
                }

                return base.VisitMethodCall(node);
            }

            protected override Expression VisitConstant(ConstantExpression node)
            {
                // the body of a MAP, FILTER or SORT, or a path filter: it runs with the parameters of this expression
                if (node.Value is BsonExpression nested) this.Visit(nested.Expression);

                return node;
            }

            private bool HasValue(string name) =>
                _expression.Parameters?.ContainsKey(name) == true ||
                (_hasGroupKey && (name.Equals("key", StringComparison.OrdinalIgnoreCase) ||
                    _expression.GroupKeyAliases?.Contains(name) == true));
        }
    }
}
