using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace LiteDB.Engine
{
    /// <summary>
    /// Refuses index expressions of a v7 datafile that could run for minutes or fill the memory. No index key of v4 has more
    /// than 512 bytes, so a healthy index loses nothing by these limits, or can be created again.
    /// </summary>
    internal static class ExpressionGuardV7
    {
        private const int MAX_LENGTH = 1000;
        private const int MAX_DEPTH = 2;

        private const int MAX_SEPARATOR = 100;

        // the functions of 4.1.4 without JSON, whose parser has no limit for nested values
        private static readonly HashSet<string> _functions = new HashSet<string>((
            "COUNT MIN MAX FIRST LAST AVG SUM ALL JOIN EXTEND ITEMS MINVALUE INT32 INT64 DOUBLE DECIMAL STRING ARRAY OBJECTID " +
            "GUID DATETIME MAXVALUE IS_MINVALUE IS_NULL IS_INT32 IS_INT64 IS_DOUBLE IS_DECIMAL IS_NUMBER IS_STRING IS_DOCUMENT " +
            "IS_ARRAY IS_BINARY IS_OBJECTID IS_GUID IS_BOOLEAN IS_DATETIME IS_MAXVALUE INT LONG DATE IS_INT IS_LONG IS_BOOL IS_DATE " +
            "YEAR MONTH DAY HOUR MINUTE SECOND DATEADD DATEDIFF KEYS IIF LENGTH LOWER UPPER SUBSTRING LPAD RPAD FORMAT").Split(' '), StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> _operators = new HashSet<string>("AND OR IN LIKE BETWEEN ANY ALL".Split(' '), StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<TokenType> _pathEnds = new HashSet<TokenType> { TokenType.Word, TokenType.CloseBracket, TokenType.At, TokenType.Dollar, TokenType.Period, TokenType.CloseParenthesis };

        private static readonly HashSet<TokenType> _comparisons = new HashSet<TokenType>
        {
            TokenType.Dollar, TokenType.At, TokenType.Period, TokenType.Word, TokenType.String, TokenType.Int, TokenType.Double, TokenType.Minus,
            TokenType.Equals, TokenType.NotEquals, TokenType.Greater, TokenType.GreaterOrEquals, TokenType.Less, TokenType.LessOrEquals
        };

        /// <summary>
        /// Get the reason why an expression in the current syntax must not run, or null
        /// </summary>
        public static string FindReasonAgainst(string expression)
        {
            var tokens = new List<Token>();
            var tokenizer = new Tokenizer(expression);

            while (tokenizer.LookAhead().Type != TokenType.EOF) tokens.Add(tokenizer.ReadToken());

            var reason = FindReasonAgainstFilters(tokens);

            if (reason != null) return reason;

            // these words are operators since v5
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Type == TokenType.Word && _operators.Contains(tokens[i].Value) && (i == 0 || tokens[i - 1].Type != TokenType.Period) &&
                    (i == tokens.Count - 1 || tokens[i + 1].Type != TokenType.Colon) && IsFunction(tokens, i) == false)
                {
                    return "v4 does not have its operator " + tokens[i].Value.ToUpperInvariant();
                }
            }

            for (var i = 0; i < tokens.Count - 1; i++)
            {
                if (tokens[i].Type != TokenType.Word || tokens[i + 1].Type != TokenType.OpenParenthesis) continue;

                var name = tokens[i].Value.ToUpperInvariant();

                if (name == "JSON") return "its function JSON has no limit for nested values";
                if (_functions.Contains(name) == false) return "v4 does not have its function " + ReportV7.Shorten(name);

                if ((name == "LPAD" || name == "RPAD") && IsSmallNumber(GetSecondArgument(tokens, i + 2)) == false)
                {
                    return $"the length in {name} is not a plain number below {MAX_LENGTH}";
                }

                if (name == "JOIN" && IsPlainText(GetSecondArgument(tokens, i + 2)) == false)
                {
                    return $"the separator in JOIN is not a plain text of up to {MAX_SEPARATOR} characters";
                }

                if (name == "FORMAT" && IsPlainFormat(GetSecondArgument(tokens, i + 2)) == false)
                {
                    return "the format in FORMAT is not a plain text, or has a number of more than three digits";
                }
            }

            return null;
        }

        /// <summary>
        /// Check the filters of arrays, as in `$.items[@.price > 5]`. Each one runs for each item of its array.
        /// </summary>
        private static string FindReasonAgainstFilters(List<Token> tokens)
        {
            // positions behind the open brackets of filters, or -1 for other brackets
            var brackets = new Stack<int>();

            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Type == TokenType.OpenBracket)
                {
                    // [0], [*] and ["name"] are no filters, and a bracket that follows no path starts an array
                    var isSimple = i + 2 < tokens.Count && tokens[i + 2].Type == TokenType.CloseBracket && tokens[i + 1].Type != TokenType.Word;
                    var isPath = i > 0 && _pathEnds.Contains(tokens[i - 1].Type);

                    brackets.Push(isPath && isSimple == false ? i + 1 : -1);

                    if (brackets.Count(x => x >= 0) > MAX_DEPTH) return "its filters are nested too deeply";
                }
                else if (tokens[i].Type == TokenType.CloseBracket && brackets.Count > 0)
                {
                    var start = brackets.Pop();

                    if (start < 0) continue;

                    // a path from the root is the same for each item, and can be as long as the document
                    var filter = tokens.GetRange(start, i - start);

                    if (filter.Any(x => x.Type == TokenType.Dollar) && filter.All(x => _comparisons.Contains(x.Type)) == false)
                    {
                        return "a filter does more than compare with a path from the root";
                    }
                }
            }

            return null;
        }

        private static List<Token> GetSecondArgument(List<Token> tokens, int position)
        {
            var depth = 0;
            var commas = 0;
            var result = new List<Token>();

            for (; position < tokens.Count; position++)
            {
                var type = tokens[position].Type;

                if (type == TokenType.CloseParenthesis || type == TokenType.CloseBracket || type == TokenType.CloseBrace) depth--;
                if (depth < 0 || (type == TokenType.Comma && depth == 0 && ++commas == 2)) break;
                if (type == TokenType.OpenParenthesis || type == TokenType.OpenBracket || type == TokenType.OpenBrace) depth++;

                if (commas == 1) result.Add(tokens[position]);
            }

            // the first one is the comma
            return result.Skip(1).ToList();
        }

        private static bool IsFunction(List<Token> tokens, int position) =>
            position < tokens.Count - 1 && tokens[position + 1].Type == TokenType.OpenParenthesis && _functions.Contains(tokens[position].Value);

        // the separator can be left out
        private static bool IsPlainText(List<Token> argument) => argument.Count == 0 ||
            (argument.Count == 1 && argument[0].Type == TokenType.String && argument[0].Value.Length <= MAX_SEPARATOR);

        private static bool IsSmallNumber(List<Token> argument) => argument.Count == 1 && argument[0].Type == TokenType.Int &&
            int.TryParse(argument[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length < MAX_LENGTH;

        // only the precision of a standard format makes a text that is longer than the format
        private static bool IsPlainFormat(List<Token> argument) => argument.Count == 1 && argument[0].Type == TokenType.String &&
            Regex.IsMatch(argument[0].Value, @"[{}]|^\s*[A-Za-z]\s*0*[1-9]\d{3}") == false;
    }
}
