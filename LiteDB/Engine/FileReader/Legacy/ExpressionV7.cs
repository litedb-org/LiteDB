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
        /// Tell if a translated expression calls a function that v4 does not have, or fills a text up to a length that is
        /// not a small number. No index key of v4 has more than 512 bytes.
        /// </summary>
        public static bool IsForeign(string expression)
        {
            var tokens = new List<Token>();
            var tokenizer = new Tokenizer(expression);

            while (tokenizer.LookAhead().Type != TokenType.EOF) tokens.Add(tokenizer.ReadToken());

            for (var i = 0; i < tokens.Count - 1; i++)
            {
                if (tokens[i].Type != TokenType.Word || tokens[i + 1].Type != TokenType.OpenParenthesis) continue;

                var name = tokens[i].Value.ToUpperInvariant();

                if (name == "IS_MATCH" || name == "MATCH" || name == "SPLIT" || name == "REPLACE") return true;
                if ((name == "LPAD" || name == "RPAD") && HasSmallLength(tokens, i + 2) == false) return true;
            }

            return false;
        }

        /// <summary>
        /// Tell if the second argument of a function is a number below 1000
        /// </summary>
        private static bool HasSmallLength(List<Token> tokens, int position)
        {
            for (var depth = 0; position < tokens.Count - 2; position++)
            {
                var type = tokens[position].Type;

                if (type == TokenType.Comma && depth == 0)
                {
                    return tokens[position + 1].Type == TokenType.Int && tokens[position + 1].Value.Length <= 3 &&
                        tokens[position + 2].Type == TokenType.Comma;
                }

                if (type == TokenType.OpenParenthesis || type == TokenType.OpenBracket || type == TokenType.OpenBrace) depth++;
                if (type == TokenType.CloseParenthesis || type == TokenType.CloseBracket || type == TokenType.CloseBrace) depth--;
            }

            return false;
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
