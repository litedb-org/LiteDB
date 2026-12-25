using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LiteDB.Engine
{
    /// <summary>
    /// Translates the parts of a v4 index expression that the current parser accepts with another meaning:
    /// `$.first-name` is one field in v4 and a subtraction now. Everything else stays as it is.
    /// </summary>
    internal static class ExpressionV7
    {
        // v4 reads a field name as long as possible, with dashes and dollar signs, and the first one needs no dot
        private const string FIELD = @"[\$\-\w]+";

        private static readonly Regex _tokens = new Regex(
            @"(?<text>'[^']*')|" +
            @"(?<root>[\$@])(\.?(?<field>" + FIELD + @"))?(\.(?<field>" + FIELD + @"))*|" +
            @"(?<open>\[)|" +
            @"(?<close>\])(\.(?<field>" + FIELD + @"))*|" +
            @"(?<minus>-)(?=-)", RegexOptions.ExplicitCapture);

        /// <exception cref="LiteException">The expression has a field that the current syntax cannot name</exception>
        public static string Translate(string expression)
        {
            var brackets = new Stack<int>();

            return _tokens.Replace(expression, token =>
            {
                // a backslash is an escape character in the current version only
                if (token.Groups["text"].Success) return token.Value.Replace(@"\", @"\\");

                // two of them start a comment in the current version
                if (token.Groups["minus"].Success) return "- ";

                if (token.Groups["open"].Success)
                {
                    brackets.Push(token.Index + 1);
                    return token.Value;
                }

                var fields = token.Groups["field"].Captures.Cast<Capture>().Select(x => FormatField(x.Value)).ToList();

                if (token.Groups["root"].Success) return token.Groups["root"].Value + string.Concat(fields);

                // behind [*] or a filter starts a new expression, where a bracket would be an array
                var start = brackets.Count > 0 ? brackets.Pop() : token.Index;
                var isElement = Regex.IsMatch(expression.Substring(start, token.Index - start), @"^\s*-?\d+\s*$");
                var current = !isElement && fields.Count > 0 && fields[0].StartsWith(".[") ? ".@" : "";

                return "]" + current + string.Concat(fields);
            });
        }

        private static string FormatField(string name)
        {
            if (name == "$") throw new LiteException(0, "The field name `$` is not supported in an expression.");

            return "." + BsonExpressionFormatter.PathField(name);
        }
    }
}
