using System;
using System.Linq.Expressions;

namespace LiteDB.Engine
{
    internal static class IndexExpressionIdentity
    {
        internal static bool Matches(string indexSource, BsonExpression expression)
        {
            return expression != null && (MatchesExactly(indexSource, expression) ||
                // `Tags ANY = 1` also searches an index on `Tags[*]`, the usual index on an array field. That index has
                // no key for a document whose Tags is no array, so this selects only array items.
                (expression.ConvertsOnlyInput && indexSource == expression.Source));
        }

        /// <summary>
        /// The index holds the values of this expression in every document.
        /// </summary>
        internal static bool MatchesExactly(string indexSource, BsonExpression expression)
        {
            return expression != null && (indexSource == expression.ExactSource || MatchesMemberPath(indexSource, expression));
        }

        /// <summary>
        /// The index on `MAP(Tags => @.Name)` has every key of `MAP(Tags[*] => @.Name)`, and others where Tags is no
        /// array. It serves the second form if the filter still runs on the documents. It also gives the order of the
        /// documents with items; ordering by an index returns the others too, at their own key.
        /// </summary>
        internal static bool HoldsMore(string indexSource, BsonExpression expression)
        {
            // A system collection has no index expression.
            if (indexSource == null || expression == null || expression.IsScalar || !expression.IsSourceExact) return false;
            if (!AddsOneSelector(indexSource, expression.Source)) return false;
            var indexed = BsonExpression.Create(indexSource);
            return indexed.ConvertsOnlyInput && indexed.Source == expression.Source;
        }

        // Tells other indexes apart without parsing them: the second text is the first one with one more `[*]`.
        private static bool AddsOneSelector(string text, string longer)
        {
            const string selector = "[*]";
            if (text.Length + selector.Length != longer.Length) return false;
            var same = 0;
            while (same < text.Length && text[same] == longer[same]) same++;
            return string.CompareOrdinal(longer, same, selector, 0, selector.Length) == 0 &&
                string.CompareOrdinal(text, same, longer, same + selector.Length, text.Length - same) == 0;
        }

        /// <summary>
        /// A path without a selector, call or operator converts nothing, so its text has no other form.
        /// </summary>
        internal static bool HasOneForm(string source) => source.IndexOfAny(new[] { '(', '[', ' ' }) < 0;

        /// <summary>
        /// An existing index with this text counts as the index on this expression. Earlier versions always stored
        /// Source, for either form, so an application that ensures both forms under one name must still start. Only a
        /// unique index on the other form is no such index, unless its text is the ambiguous Source.
        /// </summary>
        internal static bool WasStoredFor(string indexSource, BsonExpression expression, bool unique)
        {
            if (indexSource == expression.ExactSource || indexSource == expression.Source) return true;
            // A custom engine may report an index without its text, or one that only it can read.
            if (unique || indexSource == null || HasOneForm(indexSource)) return false;
            // An earlier version stored `$.a - -1` as `$.a--1`, which reads as `$.a` and a comment.
            try
            {
                var stored = BsonExpression.Create(indexSource);
                return stored.Source == expression.Source && stored.ExactSource == indexSource;
            }
            catch (LiteException)
            {
                return false;
            }
        }

        private static bool MatchesMemberPath(string indexSource, BsonExpression expression)
        {
            // Only member names can differ here: every access is a MEMBER_PATH
            // over the document. Computed literals and array selectors need their
            // exact identities even when the expression is scalar and path-shaped.
            return expression.IsScalar && expression.UsedFields.Count == 1 &&
                string.Equals(indexSource, expression.Source, StringComparison.OrdinalIgnoreCase) &&
                IsMemberPath(expression);
        }

        internal static bool IsMemberPath(BsonExpression field)
        {
            return TryGetMemberDepth(field, out _);
        }

        internal static bool PathsMayOverlap(BsonExpression left, BsonExpression right)
        {
            if (!TryGetMemberDepth(left, out var leftDepth) || !TryGetMemberDepth(right, out var rightDepth)) return true;
            var leftPath = left.Expression;
            var rightPath = right.Expression;
            while (leftDepth > rightDepth) { leftPath = ((MethodCallExpression)leftPath).Arguments[0]; leftDepth--; }
            while (rightDepth > leftDepth) { rightPath = ((MethodCallExpression)rightPath).Arguments[0]; rightDepth--; }
            while (leftDepth-- > 0)
            {
                var leftMember = (MethodCallExpression)leftPath;
                var rightMember = (MethodCallExpression)rightPath;
                if (!string.Equals((string)((ConstantExpression)leftMember.Arguments[1]).Value,
                    (string)((ConstantExpression)rightMember.Arguments[1]).Value, StringComparison.OrdinalIgnoreCase)) return false;
                leftPath = leftMember.Arguments[0];
                rightPath = rightMember.Arguments[0];
            }
            return true;
        }

        private static bool TryGetMemberDepth(BsonExpression field, out int members)
        {
            members = 0;
            if (field.Type != BsonExpressionType.Path) return false;
            var expression = field.Expression;
            while (expression is MethodCallExpression member && member.Method == BsonExpressionFactory._memberPathMethod &&
                member.Arguments[1] is ConstantExpression name && name.Value is string)
            {
                if (++members > 64) return false;
                expression = member.Arguments[0];
            }
            return members != 0 && expression is ParameterExpression parameter &&
                (parameter.Type == typeof(BsonDocument) || parameter.Type == typeof(BsonValue));
        }

        internal static string RootFieldSource(string field) =>
            field == "$" ? null : "$." + BsonExpressionFormatter.PathField(field);
    }
}
