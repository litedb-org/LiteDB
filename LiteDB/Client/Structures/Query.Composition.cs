using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace LiteDB
{
    public partial class Query
    {
        private static BsonExpression Compose(BsonExpression left, BsonExpression right, string operation)
        {
            var parameters = new BsonDocument();
            var groupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            var leftSource = Operand(left, operation, CopyExpression(left, parameters, groupKeys, ref index));
            var rightSource = Operand(right, operation, CopyExpression(right, parameters, groupKeys, ref index));
            var result = BsonExpression.Create($"({leftSource} {operation} {rightSource})", parameters);
            result.GroupKeyAliases = groupKeys;
            return result;
        }

        // `a = 1 OR a = 2` inside an AND needs parentheses. Without them only its last part belongs to the AND.
        private static string Operand(BsonExpression expression, string operation, string source) =>
            BsonExpressionFactory.BindsWeaker(expression, operation) ? "(" + source + ")" : source;

        // The conditions of a WHERE clause as one text. A single one is no operand and stays as it was written.
        private static string JoinConditions(List<BsonExpression> conditions) => conditions.Count == 1
            ? conditions[0].ExactSource
            : string.Join(" AND ", conditions.Select(x => Operand(x, "AND", x.ExactSource)));

        // `q3_name` is the `name` of an operand that was composed itself. The prefixes must not add up.
        private static string WrittenName(string name)
        {
            var end = 1;
            while (end < name.Length && name[end] >= '0' && name[end] <= '9') end++;
            return name[0] == 'q' && end > 1 && end + 1 < name.Length && name[end] == '_' ? name.Substring(end + 1) : name;
        }

        private static string CopyExpression(BsonExpression expression, BsonDocument parameters,
            HashSet<string> groupKeys, ref int index)
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (expression.Parameters != null)
            {
                foreach (var parameter in expression.Parameters)
                {
                    var name = "q" + index++;
                    names[parameter.Key] = name;
                    parameters[name] = SnapshotQueryValue(parameter.Value);
                }
            }

            var source = expression.ExactSource;
            var tokenizer = new Tokenizer(source);
            var builder = new StringBuilder();
            var offset = 0;
            Token token;
            while ((token = tokenizer.ReadToken(false)).Type != TokenType.EOF)
            {
                if (token.Type != TokenType.At) continue;
                var next = tokenizer.LookAhead(false);
                if (next.Type != TokenType.Word && next.Type != TokenType.Int) continue;
                tokenizer.ReadToken(false);
                if (!names.TryGetValue(next.Value, out var name))
                {
                    // Rename unbound parameters too so another operand cannot bind
                    // them accidentally. The error for a missing value shows the name. Standalone @ current-item paths stay intact.
                    names[next.Value] = name = "q" + index++ + (expression.IsGroupKey(next.Value) ? "" : "_" + WrittenName(next.Value));
                }
                if (expression.IsGroupKey(next.Value)) groupKeys.Add(name);

                // At.Position is one-based, so it is the zero-based start of the
                // following name. Tokenization protects quoted strings/field names.
                var start = checked((int)token.Position);
                builder.Append(source, offset, start - offset);
                builder.Append(name);
                offset = start + next.Value.Length;
            }
            builder.Append(source, offset, source.Length - offset);
            return builder.ToString();
        }
    }
}
