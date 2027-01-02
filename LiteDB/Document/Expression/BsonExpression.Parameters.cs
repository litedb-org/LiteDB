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

            var missing = new ParameterSearch(name =>
                expression.Parameters?.ContainsKey(name) != true && !(hasGroupKey && expression.IsGroupKey(name))).Run(expression);

            if (missing != null) throw LiteException.ParameterWithoutValue(missing, expression);
        }

        /// <summary>
        /// The result depends on a parameter, also if only the body of a MAP, FILTER or SORT uses it
        /// </summary>
        internal static bool ReadsParameters(BsonExpression expression) =>
            expression?.Expression != null && new ParameterSearch(name => true).Run(expression) != null;

        /// <summary>
        /// The name stands for the key of a group: @key, or the name that the composition of a query gave it
        /// </summary>
        internal bool IsGroupKey(string name) =>
            name.Equals("key", StringComparison.OrdinalIgnoreCase) || this.GroupKeyAliases?.Contains(name) == true;

        /// <summary>
        /// Finds the first matching parameter. Visits with a list of its own instead of recursion, because a filter can
        /// have thousands of terms.
        /// </summary>
        private sealed class ParameterSearch : ExpressionVisitor
        {
            private readonly Stack<Expression> _pending = new Stack<Expression>();
            private readonly Func<string, bool> _matches;
            private string _found;

            public ParameterSearch(Func<string, bool> matches) => _matches = matches;

            public string Run(BsonExpression expression)
            {
                _pending.Push(expression.Expression);

                while (_found == null && _pending.Count > 0) base.Visit(_pending.Pop());

                return _found;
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
                    name.Length > 0 && _matches(name)) _found = name;

                return base.VisitMethodCall(node);
            }

            protected override Expression VisitConstant(ConstantExpression node)
            {
                // the body of a MAP, FILTER or SORT, or a path filter: it runs with the parameters of this expression
                if (node.Value is BsonExpression nested) this.Visit(nested.Expression);

                return node;
            }
        }
    }
}
