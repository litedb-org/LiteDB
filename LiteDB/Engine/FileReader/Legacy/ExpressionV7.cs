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
            // what ends an expression in v4: a comparison, a value behind a value, or a dot without a field name
            @"(?<end>[=!<>&\|,]|(?<=[\w\]\)\}'\$@])\s+(?=[\w'\$@\[\{\.])|(?<dot>(?<=[\$@\w\]\-])\.(?![\$\-\w])))", RegexOptions.ExplicitCapture);

        private static readonly Regex _texts = new Regex(@"'(\\.|[^'\\])*'|""(\\.|[^""\\])*""", RegexOptions.Singleline);
        private static readonly Regex _foreignFunctions = new Regex(@"\b(IS_MATCH|MATCH|SPLIT|REPLACE)\s*\(", RegexOptions.IgnoreCase);
        private static readonly Regex _padFunctions = new Regex(@"\b[LR]PAD\s*\(", RegexOptions.IgnoreCase);
        private static readonly Regex _longNumber = new Regex(@"(?<![\w$.])\d{4}");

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

        /// <summary>
        /// Tell if a translated expression calls a function that v4 does not have, or fills a text up to a length that no
        /// index key of v4 has (512 bytes)
        /// </summary>
        public static bool IsForeign(string expression)
        {
            var code = _texts.Replace(expression, "''");

            return _foreignFunctions.IsMatch(code) || _padFunctions.Matches(code).Cast<Match>().Any(x => _longNumber.IsMatch(GetSecondArgument(code, x.Index + x.Length)));
        }

        private static string GetSecondArgument(string code, int position)
        {
            var depth = 0;
            var start = -1;

            for (; position < code.Length; position++)
            {
                var c = code[position];

                if (c == ',' && depth == 0)
                {
                    if (start >= 0) break;

                    start = position + 1;
                }

                if (c == '(' || c == '[' || c == '{') depth++;
                if ((c == ')' || c == ']' || c == '}') && depth-- == 0) break;
            }

            return start < 0 ? "" : code.Substring(start, position - start);
        }

        private static string Translate(string expression, Match token, Stack<int> brackets)
        {
            // a backslash is an escape character in the current version only
            if (token.Groups["text"].Success) return token.Value.Replace(@"\", @"\\");

            // two of them start a comment in the current version
            if (token.Groups["minus"].Success) return "- ";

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
