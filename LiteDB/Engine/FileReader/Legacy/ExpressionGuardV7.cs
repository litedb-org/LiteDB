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
            "YEAR MONTH DAY HOUR MINUTE SECOND DATEADD DATEDIFF KEYS IIF LENGTH LOWER UPPER SUBSTRING LPAD RPAD FORMAT " +
            // a translated expression can have these operators before a bracket
            "AND OR").Split(' '), StringComparer.OrdinalIgnoreCase);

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

            GetDepth(tokens, out var loops, out var values);

            if (loops > MAX_DEPTH) return "its filters are nested too deeply";
            if (values > MAX_DEPTH) return "its documents or arrays are nested too deeply";
            if (HasLongFilter(tokens)) return "a filter does more than compare with a path from the root";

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
        /// A filter runs for each item of its array. A path from the root is the same for each, and can be as long as the
        /// document.
        /// </summary>
        private static bool HasLongFilter(List<Token> tokens)
        {
            // positions behind the open brackets
            var brackets = new Stack<int>();

            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Type == TokenType.OpenBracket) brackets.Push(i + 1);
                if (tokens[i].Type != TokenType.CloseBracket || brackets.Count == 0) continue;

                var start = brackets.Pop();

                if (GetBracket(tokens, start - 1) != Bracket.Filter) continue;

                var filter = Enumerable.Range(start, i - start).ToList();

                if (filter.Exists(x => tokens[x].Type == TokenType.Dollar) && filter.TrueForAll(x => IsComparison(tokens, x)) == false) return true;
            }

            return false;
        }

        // .["first-name"] and [0] are steps of a path, and a parenthesis without a function groups comparisons
        private static bool IsComparison(List<Token> tokens, int position)
        {
            switch (tokens[position].Type)
            {
                case TokenType.CloseBracket:
                case TokenType.CloseParenthesis:
                    return true;

                case TokenType.OpenBracket:
                    return GetBracket(tokens, position) == Bracket.Other;

                case TokenType.OpenParenthesis:
                    return tokens[position - 1].Type != TokenType.Word || IsCall(tokens, position, "AND") || IsCall(tokens, position, "OR");

                default:
                    return _comparisons.Contains(tokens[position].Type);
            }
        }

        /// <summary>
        /// Count the levels of loops inside loops: each one multiplies the time by the length of its array. Count the
        /// levels of documents and arrays too: as a text, each one doubles the escape characters of the inner ones.
        /// </summary>
        private static void GetDepth(List<Token> tokens, out int loops, out int values)
        {
            var brackets = new Stack<Bracket>();

            loops = values = 0;

            for (var i = 0; i < tokens.Count; i++)
            {
                var bracket = GetBracket(tokens, i);

                if (bracket != Bracket.None) brackets.Push(bracket);

                // [*] and ITEMS are loops that nothing can be nested in
                var isLoop = bracket == Bracket.All || (bracket == Bracket.Other && IsCall(tokens, i, "ITEMS"));

                loops = Math.Max(loops, brackets.Count(x => x == Bracket.Filter) + (isLoop ? 1 : 0));
                values = Math.Max(values, brackets.Count(x => x == Bracket.Value));

                if (tokens[i].Type == TokenType.CloseBracket || tokens[i].Type == TokenType.CloseBrace || tokens[i].Type == TokenType.CloseParenthesis)
                {
                    if (brackets.Count > 0) brackets.Pop();
                }
            }
        }

        // the name of a function stands before its parenthesis
        private static bool IsCall(List<Token> tokens, int position, string name) => tokens[position].Type == TokenType.OpenParenthesis &&
            position > 0 && tokens[position - 1].Type == TokenType.Word && string.Equals(tokens[position - 1].Value, name, StringComparison.OrdinalIgnoreCase);

        private enum Bracket { None, Other, All, Filter, Value }

        private static Bracket GetBracket(List<Token> tokens, int position)
        {
            var previous = position > 0 ? tokens[position - 1] : null;

            switch (tokens[position].Type)
            {
                case TokenType.OpenBrace:
                    return Bracket.Value;

                case TokenType.OpenParenthesis:
                    return IsCall(tokens, position, "ARRAY") ? Bracket.Value : Bracket.Other;

                case TokenType.OpenBracket:
                    // .["name"]
                    if (previous?.Type == TokenType.Period) return Bracket.Other;

                    var isPath = previous != null && (previous.Type == TokenType.CloseBracket || previous.Type == TokenType.CloseParenthesis || previous.Type == TokenType.Dollar || previous.Type == TokenType.At ||
                        (previous.Type == TokenType.Word && position > 1 && tokens[position - 2].Type == TokenType.Period));

                    if (isPath == false) return Bracket.Value;

                    var content = tokens.Skip(position + 1).TakeWhile(x => x.Type != TokenType.CloseBracket).Take(3).Select(x => x.Type).ToList();

                    if (content.Count == 1 && content[0] == TokenType.Asterisk) return Bracket.All;

                    return content.LastOrDefault() == TokenType.Int && (content.Count == 1 || (content.Count == 2 && content[0] == TokenType.Minus)) ? Bracket.Other : Bracket.Filter;

                default:
                    return Bracket.None;
            }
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
