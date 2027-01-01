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
        private const int MAX_DEPTH = 2;

        // all widths of an expression together: LPAD, RPAD and the precision in FORMAT
        private const int MAX_WIDTH = 1000;

        // all separators of an expression together
        private const int MAX_SEPARATOR = 100;

        // higher than all limits
        private const int NOT_CONSTANT = 1000000;

        // arrays and documents that an expression makes inside each other
        private const int MAX_VALUE_DEPTH = 3;

        // each path can lead to a value as large as the document
        private const int MAX_PATHS = 10;

        // the functions of 4.1.4 without JSON, whose parser has no limit for nested values
        private static readonly HashSet<string> _functions = new HashSet<string>((
            "COUNT MIN MAX FIRST LAST AVG SUM ALL JOIN EXTEND ITEMS MINVALUE INT32 INT64 DOUBLE DECIMAL STRING ARRAY OBJECTID " +
            "GUID DATETIME MAXVALUE IS_MINVALUE IS_NULL IS_INT32 IS_INT64 IS_DOUBLE IS_DECIMAL IS_NUMBER IS_STRING IS_DOCUMENT " +
            "IS_ARRAY IS_BINARY IS_OBJECTID IS_GUID IS_BOOLEAN IS_DATETIME IS_MAXVALUE INT LONG DATE IS_INT IS_LONG IS_BOOL IS_DATE " +
            "YEAR MONTH DAY HOUR MINUTE SECOND DATEADD DATEDIFF KEYS IIF LENGTH LOWER UPPER SUBSTRING LPAD RPAD FORMAT " +
            // a translated expression can have these operators before a bracket
            "AND OR").Split(' '), StringComparer.OrdinalIgnoreCase);

        // functions that read a list without keeping its values
        private static readonly HashSet<string> _aggregates = new HashSet<string>("COUNT MIN MAX FIRST LAST AVG SUM ALL".Split(' '), StringComparer.OrdinalIgnoreCase);

        // functions that make an array or a document
        private static readonly HashSet<string> _builders = new HashSet<string>(new[] { "ARRAY", "EXTEND" }, StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> _constants = new HashSet<string>(new[] { "true", "false", "null" }, StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> _operators = new HashSet<string>("AND OR IN LIKE BETWEEN ANY ALL".Split(' '), StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<TokenType> _pathEnds = new HashSet<TokenType> { TokenType.Word, TokenType.CloseBracket, TokenType.At, TokenType.Dollar, TokenType.Period, TokenType.CloseParenthesis };

        /// <summary>
        /// Get the reason why an expression that <see cref="ExpressionV7"/> translated must not run, or null
        /// </summary>
        public static string FindReasonAgainst(string expression)
        {
            var tokens = new List<Token>();
            var tokenizer = new Tokenizer(expression);

            while (tokenizer.LookAhead().Type != TokenType.EOF) tokens.Add(tokenizer.ReadToken());

            var reason = FindReasonAgainstBrackets(tokens);

            if (reason != null) return reason;

            if (Enumerable.Range(0, tokens.Count).Count(x => IsPathStart(tokens, x)) > MAX_PATHS) return $"it reads more than {MAX_PATHS} values of the document";

            if (HasDeepValues(tokens)) return $"it has more than {MAX_VALUE_DEPTH} arrays or documents inside each other";

            // `*` is the whole document in v5, and v4 has it only in `[*]` and for a multiplication
            if (Enumerable.Range(0, tokens.Count).Any(x => tokens[x].Type == TokenType.Asterisk && IsAllowedAsterisk(tokens, x) == false)) return "v4 does not have its value *";

            var separators = 0;
            var width = 0;

            for (var i = 0; i < tokens.Count - 1; i++)
            {
                if (tokens[i].Type != TokenType.Word || tokens[i + 1].Type != TokenType.OpenParenthesis) continue;

                var name = tokens[i].Value.ToUpperInvariant();

                if (name == "JSON") return "its function JSON has no limit for nested values";
                if (_functions.Contains(name) == false) return "v4 does not have its function " + ReportV7.Shorten(name);

                // this makes a value of each byte, and v5 collects them in an array where it needs a single value
                if (name == "ITEMS" && i > 0 && (i < 2 || tokens[i - 1].Type != TokenType.OpenParenthesis || _aggregates.Contains(tokens[i - 2].Value) == false))
                {
                    return "ITEMS can fill the memory if it is not the whole expression, or inside a function such as COUNT or MAX";
                }

                if (name == "LPAD" || name == "RPAD")
                {
                    if ((width += GetNumber(GetSecondArgument(tokens, i + 2))) >= MAX_WIDTH) return $"the length in {name} is not a plain number, or all lengths together are not below {MAX_WIDTH}";
                }
                else if (name == "FORMAT")
                {
                    if ((width += GetPrecision(GetSecondArgument(tokens, i + 2))) >= MAX_WIDTH) return $"the format in FORMAT is not a plain text, or all lengths together are not below {MAX_WIDTH}";
                }
                else if (name == "JOIN")
                {
                    if ((separators += GetSeparator(GetSecondArgument(tokens, i + 2))) > MAX_SEPARATOR) return $"the separator in JOIN is not a plain text, or all separators together have more than {MAX_SEPARATOR} characters";
                }
            }

            return null;
        }

        /// <summary>
        /// v5 turns an array or a document into JSON where it needs a text. That doubles all quotes, for each one around it.
        /// </summary>
        private static bool HasDeepValues(List<Token> tokens)
        {
            // open brackets of all kinds: does it make an array or a document?
            var brackets = new Stack<bool>();

            for (var i = 0; i < tokens.Count; i++)
            {
                switch (tokens[i].Type)
                {
                    case TokenType.OpenBrace: brackets.Push(true); break;
                    case TokenType.OpenBracket: brackets.Push(IsPathEnd(tokens, i - 1) == false); break;
                    case TokenType.OpenParenthesis: brackets.Push(i > 0 && _builders.Contains(tokens[i - 1].Value ?? "")); break;
                    case TokenType.CloseBrace: case TokenType.CloseBracket: case TokenType.CloseParenthesis:
                        if (brackets.Count > 0) brackets.Pop();
                        break;
                }

                if (brackets.Count(x => x) > MAX_VALUE_DEPTH) return true;
            }

            return false;
        }

        private static bool IsAllowedAsterisk(List<Token> tokens, int position)
        {
            if (position == 0 || position == tokens.Count - 1) return false;

            var before = tokens[position - 1].Type;

            // the asterisk of a path is between its brackets
            if (before == TokenType.OpenBracket) return position > 1 && _pathEnds.Contains(tokens[position - 2].Type) && tokens[position + 1].Type == TokenType.CloseBracket;

            return _pathEnds.Contains(before) || before == TokenType.CloseBrace || before == TokenType.String || before == TokenType.Int || before == TokenType.Double;
        }

        /// <summary>
        /// Check the filters of arrays, as in `$.items[@.price > 5]`, and what follows the brackets. Both run for each item of an array.
        /// </summary>
        private static string FindReasonAgainstBrackets(List<Token> tokens)
        {
            // positions behind the open brackets of filters, or -1 for other brackets
            var brackets = new Stack<int>();

            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Type == TokenType.OpenBracket)
                {
                    // [0], [-1], [*] and ["name"] are no filters, and a bracket that follows no path starts an array
                    var isSimple = i + 2 < tokens.Count && tokens[i + 2].Type == TokenType.CloseBracket && tokens[i + 1].Type != TokenType.Word;
                    var isFromEnd = i + 3 < tokens.Count && tokens[i + 1].Type == TokenType.Minus && tokens[i + 2].Type == TokenType.Int && tokens[i + 3].Type == TokenType.CloseBracket;

                    brackets.Push(IsPathEnd(tokens, i - 1) && isSimple == false && isFromEnd == false ? i + 1 : -1);

                    if (brackets.Count(x => x >= 0) > MAX_DEPTH) return "its filters are nested too deeply";
                }
                else if (tokens[i].Type == TokenType.CloseBracket && brackets.Count > 0)
                {
                    var start = brackets.Pop();

                    if (start < 0) continue;

                    // a value from the root can be as long as the document, and it would be read for each item
                    if (tokens.GetRange(start, i - start).Any(x => x.Type == TokenType.Dollar)) return "a filter has a path that starts at the root ($)";
                }
                else if (tokens[i].Type == TokenType.Period && i > 0 && tokens[i - 1].Type == TokenType.CloseBracket)
                {
                    // v4 has only a field name there, and v5 any expression, which runs for each item. The translation writes some names
                    // as ["name"], and @ before them.
                    var next = i + 1 < tokens.Count ? tokens[i + 1].Type : TokenType.EOF;
                    var isField = next == TokenType.Word && (i + 2 == tokens.Count || tokens[i + 2].Type != TokenType.OpenParenthesis);
                    var isName = next == TokenType.OpenBracket && i + 3 < tokens.Count && tokens[i + 2].Type == TokenType.String && tokens[i + 3].Type == TokenType.CloseBracket;

                    if (isField == false && isName == false && next != TokenType.At) return "what follows the brackets of an array is not the name of a field";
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

        // the words AND and OR are operators there
        private static bool IsPathEnd(List<Token> tokens, int position) => position >= 0 && _pathEnds.Contains(tokens[position].Type) &&
            (tokens[position].Type != TokenType.Word || (position > 0 && tokens[position - 1].Type == TokenType.Period) || _operators.Contains(tokens[position].Value) == false);

        // a word that is no function, no operator, no constant and no field of another value is a field of the document
        private static bool IsPathStart(List<Token> tokens, int position)
        {
            var token = tokens[position];

            if (token.Type == TokenType.Dollar) return true;
            if (token.Type == TokenType.At) return position == 0 || tokens[position - 1].Type != TokenType.Period;
            if (token.Type != TokenType.Word || _constants.Contains(token.Value) || _operators.Contains(token.Value)) return false;

            var next = position + 1 < tokens.Count ? tokens[position + 1].Type : TokenType.EOF;

            return next != TokenType.OpenParenthesis && next != TokenType.Colon && (position == 0 || tokens[position - 1].Type != TokenType.Period);
        }

        // The following return the highest number if the argument is not a constant. The sums stay below the limit of an int,
        // because the first one over its own limit ends the check.

        // the separator can be left out
        private static int GetSeparator(List<Token> argument) =>
            argument.Count == 0 ? 0 :
            argument.Count == 1 && argument[0].Type == TokenType.String ? argument[0].Value.Length : NOT_CONSTANT;

        private static int GetNumber(List<Token> argument) => argument.Count == 1 && argument[0].Type == TokenType.Int ? ParseLimited(argument[0].Value) : NOT_CONSTANT;

        // only the precision of a standard format makes a text that is longer than the format
        private static int GetPrecision(List<Token> argument)
        {
            if (argument.Count != 1 || argument[0].Type != TokenType.String || argument[0].Value.IndexOfAny(new[] { '{', '}' }) >= 0) return NOT_CONSTANT;

            var match = Regex.Match(argument[0].Value, @"^\s*[A-Za-z]\s*([0-9]+)");

            return match.Success ? ParseLimited(match.Groups[1].Value) : 0;
        }

        private static int ParseLimited(string digits) =>
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? Math.Min(number, NOT_CONSTANT) : NOT_CONSTANT;
    }
}
