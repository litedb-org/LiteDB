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
        /// Functions that pass dates on, compare them, or give the same result for every date. None looks at the parts or
        /// the text of a date. A name that is missing here only means that local dates are read.
        /// </summary>
        private static readonly HashSet<string> _neutral = new HashSet<string>(StringComparer.Ordinal)
        {
            "MEMBER_PATH", "ARRAY_INDEX", "ARRAY_FILTER", "DOCUMENT_INIT", "ARRAY_INIT",
            "MAP", "FILTER", "SORT",
            "EQ", "NEQ", "GT", "GTE", "LT", "LTE", "BETWEEN", "IN",
            "EQ_ANY", "NEQ_ANY", "GT_ANY", "GTE_ANY", "LT_ANY", "LTE_ANY", "BETWEEN_ANY", "IN_ANY",
            "EQ_ALL", "NEQ_ALL", "GT_ALL", "GTE_ALL", "LT_ALL", "LTE_ALL", "BETWEEN_ALL", "IN_ALL",
            "COUNT", "MIN", "MAX", "FIRST", "LAST", "ANY", "ARRAY",
            "EXTEND", "ITEMS", "CONCAT", "KEYS", "VALUES", "IIF", "COALESCE", "TOP", "UNION", "EXCEPT", "DISTINCT",
            "CONTAINSKEY", "LENGTH", "OID_CREATIONTIME", "JSON",
            "IS_MINVALUE", "IS_NULL", "IS_INT32", "IS_INT64", "IS_DOUBLE", "IS_DECIMAL", "IS_NUMBER", "IS_STRING",
            "IS_DOCUMENT", "IS_ARRAY", "IS_BINARY", "IS_OBJECTID", "IS_GUID", "IS_BOOLEAN", "IS_DATETIME", "IS_MAXVALUE",
            "IS_INT", "IS_LONG", "IS_BOOL", "IS_DATE",
            // these convert strings and numbers. A date becomes null, or stays a date
            "INT32", "INT64", "INT", "LONG", "DOUBLE", "DECIMAL", "BINARY", "OBJECTID", "GUID", "BOOLEAN", "BOOL",
            "DATETIME", "DATETIME_UTC", "DATE", "DATE_UTC", "TO_UTC",
            "LOWER", "UPPER", "LTRIM", "RTRIM", "TRIM", "INDEXOF", "SUBSTRING", "REPLACE", "LPAD", "RPAD", "SPLIT", "IS_MATCH", "MATCH",
            "LIKE", "LIKE_ANY", "LIKE_ALL",
            "MULTIPLY", "DIVIDE", "MOD", "DOUBLE_NEGATE", "ABS", "ROUND", "POW"
        };

        /// <summary>
        /// The keys of this expression do not depend on the kind of a date, if local time can name the date. Where it
        /// cannot, two instants can look equal as local dates, and only the keys from UTC dates are right.
        /// </summary>
        internal static bool IsIrrelevant(BsonExpression expression) => IsNeutral(expression.Expression);

        /// <summary>
        /// The keys of this index hold parts of local dates. With UtcDate a query computes them from UTC dates, so it
        /// must not use the index. Dates as text are always UTC.
        /// </summary>
        internal static bool ReadsDateParts(BsonExpression expression) => Calls(expression, typeof(BsonExpressionMethods), _dateParts);

        /// <summary>
        /// The expression has a sum, which can be a date: `$.t + 1` can differ by an hour around a change of summer time. But
        /// indexes such as `$.first + $.last` are far too common to give them all up for that.
        /// </summary>
        internal static bool HasSum(BsonExpression expression) => Calls(expression, typeof(BsonExpressionOperators), _sums);

        private static bool Calls(BsonExpression expression, Type type, HashSet<string> names)
        {
            var visitor = new CallVisitor(type, names);
            visitor.Visit(expression.Expression);
            return visitor.Found;
        }

        private static readonly HashSet<string> _dateParts = new HashSet<string>(StringComparer.Ordinal)
        {
            "YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND", "DATEADD", "DATEDIFF", "FORMAT"
        };

        private static readonly HashSet<string> _sums = new HashSet<string>(StringComparer.Ordinal) { "ADD", "MINUS" };

        /// <summary>Looks for a call of one of these functions with an argument whose kind is not fixed</summary>
        private sealed class CallVisitor : ExpressionVisitor
        {
            private readonly Type _type;
            private readonly HashSet<string> _names;

            public CallVisitor(Type type, HashSet<string> names)
            {
                _type = type;
                _names = names;
            }

            public bool Found { get; private set; }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.DeclaringType == _type && _names.Contains(node.Method.Name) &&
                    !node.Arguments.All(HasFixedKind)) this.Found = true;
                return this.Found ? node : base.VisitMethodCall(node);
            }

            /// <summary>HOUR(TO_UTC($.t)) is the same for every kind of $.t</summary>
            private static bool HasFixedKind(Expression node) => node is ConstantExpression || node is MethodCallExpression call &&
                call.Method.DeclaringType == typeof(BsonExpressionMethods) &&
                (call.Method.Name == nameof(BsonExpressionMethods.TO_UTC) || call.Method.Name == nameof(BsonExpressionMethods.TO_LOCAL));

            protected override Expression VisitConstant(ConstantExpression node)
            {
                // the body of a filter or a map
                if (node.Value is BsonExpression body && body.Expression != null) this.Visit(body.Expression);
                return node;
            }
        }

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
