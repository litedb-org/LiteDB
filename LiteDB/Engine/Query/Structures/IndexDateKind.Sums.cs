using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace LiteDB.Engine
{
    internal static partial class IndexDateKind
    {
        private static readonly HashSet<string> _comparisons = new HashSet<string>(
            new[] { "EQ", "NEQ", "GT", "GTE", "LT", "LTE", "BETWEEN", "IN" }.SelectMany(x => new[] { x, x + "_ANY", x + "_ALL" }));

        /// <summary>
        /// The expression has a sum such as `$.t + 1`, which can be a date that depends on the kind of $.t: ticks added to a
        /// local date do not notice a change of summer time. Whether $.t is a date or a number is unknown.
        /// </summary>
        internal static bool CanAddToDates(BsonExpression expression) => HoldsSum(expression.Expression);

        private static bool HoldsSum(Expression node)
        {
            var visitor = new SumVisitor();
            visitor.Visit(node);
            return visitor.Found;
        }

        /// <summary>
        /// The value is no date anymore, but was made from a sum: STRING($.a + 1), $.a + 1 + 'x', or a comparison of the sum
        /// with something that can be a date
        /// </summary>
        private static bool ConvertsSum(MethodCallExpression node)
        {
            var name = node.Method.Name;

            if (node.Method.DeclaringType == typeof(BsonExpressionOperators))
            {
                if (IsSumOperator(node)) return node.Arguments.Any(IsText) && node.Arguments.Any(HoldsSum);

                return _comparisons.Contains(name) && node.Arguments.Any(HoldsSum) &&
                    !node.Arguments.Any(x => x is ConstantExpression constant && constant.Value is BsonValue value && (value.IsNumber || value.IsString));
            }

            return node.Method.DeclaringType == typeof(BsonExpressionMethods) && !_neutral.Contains(name) &&
                name != nameof(BsonExpressionMethods.TO_LOCAL) && node.Arguments.Any(HoldsSum);
        }

        private static bool IsSumOperator(MethodCallExpression node) =>
            node.Method.DeclaringType == typeof(BsonExpressionOperators) &&
            (node.Method.Name == nameof(BsonExpressionOperators.ADD) || node.Method.Name == nameof(BsonExpressionOperators.MINUS));

        /// <summary>A sum with a text is a text: `$.first + ' ' + $.last`. Dates in it are always UTC.</summary>
        private static bool IsText(Expression node) =>
            node is ConstantExpression constant ? constant.Value is BsonValue value && value.IsString :
            node is MethodCallExpression call && (IsSumOperator(call) ? call.Arguments.Any(IsText) :
                call.Method.DeclaringType == typeof(BsonExpressionMethods) && call.Method.Name == nameof(BsonExpressionMethods.STRING));

        /// <summary>TO_UTC($.t) is the same for every kind of $.t, and so are HOUR and sums of it</summary>
        private static bool HasFixedKind(Expression node) => node is ConstantExpression || (node is MethodCallExpression call &&
            (IsSumOperator(call) ? call.Arguments.All(HasFixedKind) :
                call.Method.DeclaringType == typeof(BsonExpressionMethods) &&
                (call.Method.Name == nameof(BsonExpressionMethods.TO_UTC) || call.Method.Name == nameof(BsonExpressionMethods.TO_LOCAL)) &&
                !call.Arguments.Any(HoldsSum)));

        private sealed class SumVisitor : ExpressionVisitor
        {
            public bool Found { get; private set; }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (IsSumOperator(node) && !HasFixedKind(node) && !node.Arguments.Any(IsText)) this.Found = true;
                return this.Found ? node : base.VisitMethodCall(node);
            }

            protected override Expression VisitConstant(ConstantExpression node)
            {
                // the body of a filter or a map
                if (node.Value is BsonExpression body && body.Expression != null) this.Visit(body.Expression);
                return node;
            }
        }
    }
}
