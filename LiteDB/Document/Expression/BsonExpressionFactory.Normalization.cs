namespace LiteDB
{
    internal static partial class BsonExpressionFactory
    {
        internal static BsonExpression RebuildLogical(BsonExpression original, BsonExpression left, BsonExpression right)
        {
            var context = new ExpressionContext();
            var lhs = Operand(left, context, NeedsGroup(original, original.Left, left));
            var rhs = Operand(right, context, NeedsGroup(original, original.Right, right));
            var result = Group(Binary(original.Type == BsonExpressionType.And ? "AND" : "OR", lhs, rhs, context, original.Parameters));
            BsonExpression.Compile(result, context);
            return result;
        }

        // Shared optimizer rewrite: values ANY = field becomes field IN ARRAY(values).
        // It must not send a structured query back through the textual frontend.
        internal static BsonExpression NormalizeContains(BsonExpression predicate)
        {
            var context = new ExpressionContext();
            var left = Operand(predicate.Right, context);
            var right = Operand(predicate.Left, context);
            var result = Binary("IN", left, ConvertToArray(right), context, predicate.Parameters);
            BsonExpression.Compile(result, context);
            return result;
        }

        // Removing a constant can leave an OR without the parentheses around it. Its text inside
        // an AND would be that of another filter, and the delegate cache would mix up the two.
        private static bool NeedsGroup(BsonExpression parent, BsonExpression before, BsonExpression after) =>
            parent.Type == BsonExpressionType.And && after.Type == BsonExpressionType.Or && !ReferenceEquals(before, after);

        // An existing expression as part of a new one. The new expression calls the original
        // function, and so does the operand when the planner runs it on its own.
        private static BsonExpression Operand(BsonExpression original, ExpressionContext context, bool group = false)
        {
            var result = group ? Group(original) : Copy(original);
            result.Expression = original.Invoke(context);
            result.ShareFunction(original);
            if (!group) result.OperatorPrecedence = original.OperatorPrecedence;
            return result;
        }
    }
}
