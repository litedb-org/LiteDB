using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LiteDB.Engine
{
    /// <summary>
    /// Translates the syntax of a v4 index expression that the current parser reads in another way: `$.first-name` is one
    /// field in v4 and a subtraction now. Functions and operators are not translated: they follow the current rules.
    /// </summary>
    internal static class ExpressionV7
    {
        // v4 reads a field name as long as possible, with dashes and dollar signs, and the first one needs no dot
        private const string FIELD = @"[\$\-\w]+";

        private static readonly Regex _tokens = new Regex(
            @"(?<text>'[^']*')|" +
            @"(?<root>[\$@])(\.?(?<field>" + FIELD + @"))?(\.(?<field>" + FIELD + @"))*|" +
            @"(?<open>[\[\(\{])|" +
            @"(?<close>\])(\.(?<field>" + FIELD + @"))*|" +
            @"(?<close>[\)\}])|" +
            @"(?<minus>-)(?=-)|" +
            @"(?<point>(?<![\w\]\)\}'\$@])\.(?=\d))|" +
            // what ends an expression in v4: a comparison, a value behind a value, or a dot without a field name
            @"(?<end>&&|\|\||[=!<>&\|,]|(?<=[\w\]\)\}'\$@])\s+(?=[\w'\$@\[\{\.])|(?<dot>(?<=[\$@\w\]\-])\.(?![\$\-\w])))", RegexOptions.ExplicitCapture);

        /// <exception cref="LiteException">The current syntax cannot express a part of it</exception>
        public static string Translate(string expression)
        {
            var result = new StringBuilder();
            var brackets = new Stack<int>();
            var position = 0;

            foreach (Match token in _tokens.Matches(expression))
            {
                // v4 ignores the rest of an index expression behind such a token, unless it is in brackets
                if (brackets.Count == 0 && (token.Groups["end"].Success || token.Groups["close"].Success))
                {
                    return result.Append(expression, position, token.Index - position).ToString();
                }

                result.Append(expression, position, token.Index - position);
                result.Append(Translate(expression, token, brackets));

                position = token.Index + token.Length;
            }

            return result.Append(expression, position, expression.Length - position).ToString();
        }

        private static string Translate(string expression, Match token, Stack<int> brackets)
        {
            // a backslash is an escape character in the current version only
            if (token.Groups["text"].Success) return token.Value.Replace(@"\", @"\\");

            // two of them start a comment in the current version
            if (token.Groups["minus"].Success) return "- ";

            // .5 is a number in v4
            if (token.Groups["point"].Success) return "0.";

            // the only spelling of these operators in v4
            if (token.Value == "&&") return " AND ";
            if (token.Value == "||") return " OR ";

            if (token.Groups["dot"].Success) throw new LiteException(0, "A dot without a field name is not supported in an expression.");

            if (token.Groups["open"].Success) brackets.Push(token.Index + 1);

            if (token.Groups["open"].Success || token.Groups["end"].Success) return token.Value;

            var fields = string.Concat(token.Groups["field"].Captures.Cast<Capture>().Select(x => FormatField(x.Value)));

            if (token.Groups["root"].Success) return token.Groups["root"].Value + fields;

            // behind [*] or a filter starts a new expression, where a bracket would be an array
            var start = brackets.Pop();
            var isElement = Regex.IsMatch(expression.Substring(start, token.Index - start), @"^\s*-?\d+\s*$");

            return token.Groups["close"].Value + (!isElement && fields.StartsWith(".[", StringComparison.Ordinal) ? ".@" : "") + fields;
        }

        private static string FormatField(string name)
        {
            if (name == "$") throw new LiteException(0, "The field name `$` is not supported in an expression.");

            return "." + BsonExpressionFormatter.PathField(name);
        }
    }
}
