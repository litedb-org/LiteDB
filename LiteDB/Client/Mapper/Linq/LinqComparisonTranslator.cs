using System;
using System.Linq.Expressions;
using System.Reflection;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal static class LinqComparisonTranslator
    {
        internal static BsonExpression Translate(BinaryExpression node, string operation, BsonExpression left,
            BsonExpression right, ExpressionContext context, BsonDocument parameters)
        {
            var comparison = Group(Binary(operation, left, right, context, parameters));
            if (!node.IsLifted || (operation != "<" && operation != "<=" && operation != ">" &&
                operation != ">=" && operation != "=" && operation != "!="))
                return comparison;
            if (!node.IsLiftedToNull && (operation == "=" || operation == "!="))
                return comparison;

            // Arithmetic and calls must evaluate both operands exactly once, even when
            // one is null. A short-circuit guard could suppress an error or repeat NOW().
            if (!CanRepeat(left) || !CanRepeat(right))
            {
                // A value that comes from outside the document keeps the comparison visible, so it can seek the index
                // of the member. The comparison stands before the guards: it evaluates the value once for each document,
                // also for a null member, and only a value that cannot change is evaluated again to refuse null.
                var member = CanRepeat(left) && IsOutsideValue(node.Right, right) ? left :
                    CanRepeat(right) && IsOutsideValue(node.Left, left) ? right : null;

                if (member != null && !node.IsLiftedToNull)
                {
                    var value = ReferenceEquals(member, left) ? right : left;
                    var guard = NotNull(member, context, parameters);

                    if (!value.IsVolatile) guard = Group(Binary("AND", guard, NotNull(value, context, parameters), context, parameters));

                    return Group(Binary("AND", comparison, guard, context, parameters));
                }

                var call = Call("LIFTED_COMPARE", new[] { left, right, Constant(operation, parameters),
                    Constant(node.IsLiftedToNull, parameters) }, context, parameters);
                // The query optimizer splits AND into WHERE terms, which must be predicates. A
                // non-null-lifted result is always a Boolean, so "= true" keeps its meaning and
                // still evaluates each operand once; liftToNull projections must keep null.
                return node.IsLiftedToNull ? call
                    : Group(Binary("=", call, Constant(true, parameters), context, parameters));
            }

            // Plain paths and bound values are safe to guard and retain the ordinary
            // relation as an index-planning term. Equality/inequality already have CLR
            // null semantics unless explicitly constructed with liftToNull: true.
            var nonNull = Group(Binary("AND",
                NotNull(left, context, parameters), NotNull(right, context, parameters),
                context, parameters));
            return node.IsLiftedToNull
                ? Call("IIF", new[] { nonNull, comparison, Constant(BsonValue.Null, parameters) }, context, parameters)
                : Group(Binary("AND", nonNull, comparison, context, parameters));
        }

        private static BsonExpression NotNull(BsonExpression operand, ExpressionContext context, BsonDocument parameters) =>
            Group(Binary("!=", operand, Constant(BsonValue.Null, parameters), context, parameters));

        /// <summary>
        /// Whether an operand reads nothing from the document. One that changes with each evaluation, like NOW(), must
        /// also have a type without null, because it cannot be compared with null first.
        /// </summary>
        private static bool IsOutsideValue(Expression node, BsonExpression operand)
        {
            if (!operand.IsScalar || !operand.IsValue || operand.UseSource) return false;
            if (!operand.IsVolatile) return true;

            while (node.NodeType == ExpressionType.Convert) node = ((UnaryExpression)node).Operand;

            return node.Type.GetTypeInfo().IsValueType && Nullable.GetUnderlyingType(node.Type) == null;
        }

        private static bool CanRepeat(BsonExpression expression) =>
            !expression.IsVolatile && (expression.Type == BsonExpressionType.Path ||
                expression.Type == BsonExpressionType.Parameter);
    }
}
