using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Tests.Expressions
{
    /// <summary>
    /// Everything a caller can observe of an expression, as text lines: its public properties or the error of
    /// Create, and the results or the error of two executions per document and collation.
    /// </summary>
    internal static class ExpressionOutcome
    {
        internal static IEnumerable<string> Describe(string text, BsonDocument parameters, IReadOnlyList<Collation> collations, IReadOnlyList<BsonDocument> documents)
        {
            BsonExpression expression = null;
            var created = Capture(() => (expression = BsonExpression.Create(text, parameters)).ToString());
            yield return created;
            if (expression == null) yield break;

            yield return $"{expression.Source} {expression.Type} {expression.IsScalar} {expression.IsImmutable} " +
                $"[{string.Join("|", expression.Fields.OrderBy(x => x, StringComparer.Ordinal))}] {ReferenceEquals(expression.Parameters, parameters)}";

            foreach (var collation in collations)
            {
                for (var i = 0; i < documents.Count; i++)
                {
                    var document = documents[i];
                    yield return $"{collation}/{i}: {Capture(() => Values(expression.Execute(document, collation)))}";
                    yield return $"{collation}/{i}: {Capture(() => Values(new[] { expression.ExecuteScalar(document, collation) }))}";
                }
            }

            yield return Capture(() => Values(expression.Execute()));
        }

        private static string Values(IEnumerable<BsonValue> values) =>
            string.Join(";", values.Select(x => x == null ? "<null>" : x.Type + " " + JsonSerializer.Serialize(x)));

        private static string Capture(Func<string> action)
        {
            try
            {
                return action();
            }
            catch (Exception error)
            {
                return $"{error.GetType().FullName} {(error as LiteException)?.ErrorCode} {error.Message} / {error.InnerException?.GetType().FullName}";
            }
        }
    }
}
