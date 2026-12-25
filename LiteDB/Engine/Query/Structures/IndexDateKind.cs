using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace LiteDB.Engine
{
    /// <summary>
    /// Decides how documents are read to generate index keys. Local time cannot name every instant: a zone repeats
    /// hours, and dates near both ends of the range do not fit. So dates are read as UTC, unless the expression computes
    /// something from a date that depends on its kind. HOUR($.t) means the local hour.
    /// </summary>
    internal static class IndexDateKind
    {
        /// <summary>
        /// Functions that pass dates on or compare them, and never look at their parts or their text. A name that is
        /// missing here only means that local dates are read.
        /// </summary>
        private static readonly HashSet<string> _neutral = new HashSet<string>(StringComparer.Ordinal)
        {
            "MEMBER_PATH", "ARRAY_INDEX", "ARRAY_FILTER", "DOCUMENT_INIT", "ARRAY_INIT",
            "MAP", "FILTER", "SORT",
            "EQ", "NEQ", "GT", "GTE", "LT", "LTE", "BETWEEN", "IN",
            "EQ_ANY", "NEQ_ANY", "GT_ANY", "GTE_ANY", "LT_ANY", "LTE_ANY", "BETWEEN_ANY", "IN_ANY",
            "EQ_ALL", "NEQ_ALL", "GT_ALL", "GTE_ALL", "LT_ALL", "LTE_ALL", "BETWEEN_ALL", "IN_ALL",
            "COUNT", "MIN", "MAX", "FIRST", "LAST", "ANY", "ARRAY",
            "EXTEND", "ITEMS", "CONCAT", "KEYS", "VALUES", "IIF", "COALESCE", "TOP", "UNION", "EXCEPT", "DISTINCT"
        };

        /// <summary>The keys of this expression are the same whether the dates of a document are read as UTC or as local time.</summary>
        internal static bool IsIrrelevant(BsonExpression expression) => IsNeutral(expression.Expression);

        private static bool IsNeutral(Expression node)
        {
            switch (node)
            {
                case ParameterExpression _:
                    return true;
                case ConstantExpression constant:
                    // the body of a filter or a map; a fixed array position has none
                    return !(constant.Value is BsonExpression body) || body.Expression == null || IsNeutral(body.Expression);
                case NewArrayExpression array:
                    return array.Expressions.All(IsNeutral);
                case ConditionalExpression condition:
                    return IsNeutral(condition.Test) && IsNeutral(condition.IfTrue) && IsNeutral(condition.IfFalse);
                case BinaryExpression logic when logic.NodeType == ExpressionType.AndAlso || logic.NodeType == ExpressionType.OrElse:
                    return IsNeutral(logic.Left) && IsNeutral(logic.Right);
                case MemberExpression member when member.Member.Name == nameof(BsonValue.AsBoolean):
                    return IsNeutral(member.Expression);
                case MethodCallExpression call when call.Method.DeclaringType == typeof(BsonExpressionBoolean):
                    return call.Arguments.All(IsNeutral);
                case MethodCallExpression call:
                    return (call.Method.DeclaringType == typeof(BsonExpressionFunctions) ||
                            call.Method.DeclaringType == typeof(BsonExpressionOperators) ||
                            call.Method.DeclaringType == typeof(BsonExpressionMethods)) &&
                        _neutral.Contains(call.Method.Name) && call.Arguments.All(IsNeutral);
                default:
                    return false;
            }
        }
    }
}
