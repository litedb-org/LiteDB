using System;
using System.Collections.Generic;
using System.Linq;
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

        private void CompareDates(MethodCallExpression node)
        {
            if (node.Method.Name == nameof(DateTime.Equals) && node.Object != null) CompareDates(node.Object, node.Arguments[0]);
            else if (node.Method.Name == nameof(Enumerable.Contains) && node.Method.DeclaringType != typeof(string))
            {
                var items = node.Object ?? node.Arguments[0];
                var item = node.Object == null && node.Arguments.Count > 1 ? node.Arguments[1] : node.Arguments[0];

                _comparesWallClock = IsRowWallClock(item) || (ParameterExpressionVisitor.Test(items) && HasWallClockItems(items));
            }
            else if (node.Object == null && node.Arguments.Count > 1 && node.Arguments.Last() is LambdaExpression lambda && HasWallClockItems(node.Arguments[0]))
            {
                // the items are translated before the lambda: `new[] { utc.Date }.Any(day => day == x.At.Date)`
                NoteItem(node.Arguments[0], lambda);

                var visitor = new ItemComparisonVisitor(this, lambda.Parameters[0]);

                visitor.Visit(lambda.Body);
                if (visitor.Found) _comparesWallClock = true;
            }
        }

        /// <summary>
        /// Finds a comparison of an item with another calendar date.
        /// </summary>
        private sealed class ItemComparisonVisitor : ExpressionVisitor
        {
            private readonly LinqExpressionTranslator _translator;
            private readonly ParameterExpression _item;

            internal bool Found { get; private set; }

            internal ItemComparisonVisitor(LinqExpressionTranslator translator, ParameterExpression item)
            {
                _translator = translator;
                _item = item;
            }

            protected override Expression VisitBinary(BinaryExpression node)
            {
                if (node.Type == typeof(bool)) Compare(node.Left, node.Right);

                return base.VisitBinary(node);
            }

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.Name == nameof(DateTime.Equals) && node.Object != null && node.Arguments.Count == 1) Compare(node.Object, node.Arguments[0]);

                return base.VisitMethodCall(node);
            }

            private void Compare(Expression left, Expression right) =>
                Found |= _translator.IsWallClock(left) && _translator.IsWallClock(right) &&
                    (LinqBindingContext.ContainsParameter(left, _item) || LinqBindingContext.ContainsParameter(right, _item));
        }

        // The parameters of lambdas over dates that start from a calendar date.
        private readonly HashSet<ParameterExpression> _wallClockItems = new HashSet<ParameterExpression>();

        private void NoteItem(Expression items, LambdaExpression lambda)
        {
            if (HasWallClockItems(items)) _wallClockItems.Add(lambda.Parameters[0]);
        }

        private bool HasWallClockItems(Expression node)
        {
            switch (node)
            {
                case NewArrayExpression array:
                    return array.NodeType == ExpressionType.NewArrayInit && array.Expressions.Any(IsWallClock);
                case UnaryExpression unary:
                    return unary.NodeType == ExpressionType.Convert && HasWallClockItems(unary.Operand);
                case ConditionalExpression conditional:
                    return HasWallClockItems(conditional.IfTrue) || HasWallClockItems(conditional.IfFalse);
                case MethodCallExpression method when method.Object == null && method.Arguments.Count > 0:
                    return method.Method.Name == nameof(Enumerable.Select) ? IsWallClockSelector(method) : HasWallClockItems(method.Arguments[0]);
                default:
                    return false;
            }
        }

        private bool IsWallClockSelector(MethodCallExpression node)
        {
            if (!(node.Arguments.Last() is LambdaExpression lambda)) return false;

            NoteItem(node.Arguments[0], lambda);

            return IsWallClock(lambda.Body);
        }

        private bool IsRowWallClock(Expression node)
        {
            var type = Nullable.GetUnderlyingType(node.Type) ?? node.Type;

            return type == typeof(DateTime) && IsWallClock(node) && ParameterExpressionVisitor.Test(node);
        }

        /// <summary>
        /// Whether a date starts from a calendar date: <c>.Date</c>, <c>new DateTime(y, m, d)</c>, parsed text, or one of
        /// several such dates.
        /// </summary>
        private bool IsWallClock(Expression node)
        {
            switch (node)
            {
                case MemberExpression member:
                    return member.Member.DeclaringType == typeof(DateTime) ? member.Member.Name == nameof(DateTime.Date) :
                        Reflection.IsNullable(member.Member.DeclaringType) && IsWallClock(member.Expression);
                case NewExpression creation:
                    return creation.Type == typeof(DateTime) && creation.Arguments.Count == 3;
                case ParameterExpression parameter:
                    return _wallClockItems.Contains(parameter);
                case MethodCallExpression method when method.Method.DeclaringType == typeof(Enumerable):
                    return method.Arguments.Last() is LambdaExpression selector && selector.ReturnType == method.Type ?
                        IsWallClockSelector(method) : HasWallClockItems(method.Arguments[0]);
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
