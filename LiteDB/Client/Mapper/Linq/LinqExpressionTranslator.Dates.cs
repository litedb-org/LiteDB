using System;
using System.Linq.Expressions;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        // Set while the sides of a comparison are translated when the engine computes one of them as a date without a kind.
        private bool _comparesWallClock;

        /// <summary>
        /// Prepare the translation of a comparison of two dates. The engine builds <c>x.At.Date</c> from year, month and
        /// day, which has no kind. The CLR compares it with <c>utcValue.Date</c> by the calendar date and ignores the
        /// kinds; the engine compares instants. So the captured side must lose its kind too, or the two midnights differ
        /// by the offset of the time zone. A translation that fails is not used again, so the caller only restores the
        /// field on success.
        /// </summary>
        private void CompareDates(Expression left, Expression right) =>
            _comparesWallClock = IsRowWallClock(left) || IsRowWallClock(right);

        private static bool IsRowWallClock(Expression node)
        {
            var type = Nullable.GetUnderlyingType(node.Type) ?? node.Type;

            return type == typeof(DateTime) && IsWallClock(node) && ParameterExpressionVisitor.Test(node);
        }

        /// <summary>
        /// Whether a date starts from a calendar date: <c>.Date</c>, <c>new DateTime(y, m, d)</c> or parsed text.
        /// </summary>
        private static bool IsWallClock(Expression node)
        {
            switch (node)
            {
                case MemberExpression member:
                    return member.Member.DeclaringType == typeof(DateTime) ? member.Member.Name == nameof(DateTime.Date) :
                        Reflection.IsNullable(member.Member.DeclaringType) && IsWallClock(member.Expression);
                case NewExpression creation:
                    return creation.Type == typeof(DateTime) && creation.Arguments.Count == 3;
                case MethodCallExpression method:
                    if (method.Type != typeof(DateTime)) return false;
                    if (method.Method.DeclaringType == typeof(DateTime) && method.Object != null)
                        return method.Method.Name != nameof(DateTime.ToUniversalTime) &&
                            method.Method.Name != nameof(DateTime.ToLocalTime) && IsWallClock(method.Object);
                    return method.Method.Name == nameof(DateTime.Parse) || method.Method.Name == nameof(Convert.ToDateTime);
                case UnaryExpression unary:
                    return unary.NodeType == ExpressionType.Convert && IsWallClock(unary.Operand);
                case ConditionalExpression conditional:
                    return IsWallClock(conditional.IfTrue) || IsWallClock(conditional.IfFalse);
                case BinaryExpression binary:
                    return binary.NodeType == ExpressionType.Coalesce ? IsWallClock(binary.Left) || IsWallClock(binary.Right) :
                        (binary.NodeType == ExpressionType.Add || binary.NodeType == ExpressionType.Subtract) &&
                            binary.Type == typeof(DateTime) && IsWallClock(binary.Left);
                default:
                    return false;
            }
        }

        internal static object WallClock(object value) =>
            value is DateTime date && date.Kind == DateTimeKind.Utc ? DateTime.SpecifyKind(date, DateTimeKind.Unspecified) : value;
    }
}
