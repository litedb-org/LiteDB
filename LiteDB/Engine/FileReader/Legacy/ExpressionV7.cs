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

        private const string NO_FIELD = "A dot without a field name is not supported in an expression.";

        private static readonly Regex _tokens = new Regex(
            @"(?<text>'[^']*')|" +
            @"(?<root>[\$@])(\.?(?<field>" + FIELD + @"))?(\.(?<field>" + FIELD + @"))*|" +
            @"(?<open>[\[\(\{])|" +
            @"(?<close>\])(\.(?<field>" + FIELD + @"))*|" +
            @"(?<close>[\)\}])|" +
            @"(?<value>(?<![\w\.])(\d+(\.\d+)?|(true|false)\b))|" +
            @"(?<operator>(?<![\w\.])((AND|OR|IN|LIKE|BETWEEN|ANY)\b(?!\s*:)|ALL\b(?!\s*[:\(])))|" +
            @"(?<minus>-)(?=-)|" +
            @"(?<point>(?<![\w\]\)\}'\$@])\.(?=\d))|" +
            // what ends an expression in v4: a comparison, a value behind a value, or a dot without a field name
            @"(?<end>&&|\|\||[=!<>&\|,]|(?<=[\w\]\)\}'\$@])\s+(?=[\w'\$@\[\{\.])|(?<dot>(?<=[\$@\w\]\-])\.(?![\$\-\w])))", RegexOptions.ExplicitCapture | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex _operator = new Regex(@"\G\s*([+\-*/%]|$)");

        // fields that would be a value in a new expression
        private static readonly Regex _literal = new Regex(@"^\.(null|true|false)(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <exception cref="LiteException">The current syntax cannot express a part of it</exception>
        public static string Translate(string expression)
        {
            var result = new StringBuilder();
            var brackets = new Stack<Level>();
            var position = 0;

            foreach (Match token in _tokens.Matches(expression))
            {
                // v4 ignores the rest of an index expression behind such a token, unless it is in brackets
                if (brackets.Count == 0 && (token.Groups["end"].Success || token.Groups["close"].Success))
                {
                    return result.Append(expression, position, token.Index - position).ToString();
                }

                result.Append(expression, position, token.Index - position);

                // [1, 2] has no path in v4, only fields and elements do
                var isPath = token.Groups["root"].Success || (token.Groups["close"].Success && brackets.Peek().IsPath);
                var length = result.Length;

                result.Append(Translate(expression, token, brackets));

                position = token.Index + token.Length;

                var isComplete = isPath || token.Groups["text"].Success || token.Groups["value"].Success || token.Groups["close"].Success;

                if (brackets.Count > 0 || isComplete == false) continue;

                if (isPath == false && token.Groups["field"].Success) return result.ToString(0, length + 1);

                // the name is damaged, and without it this would be the whole document
                if (token.Value == "$" && expression.ElementAtOrDefault(position) == '.') throw new LiteException(0, NO_FIELD);

                // v4 ignores everything behind a complete value that is not an operator
                if (_operator.IsMatch(expression, position) == false && (isPath && expression[position] == '[') == false) return result.ToString();
            }

            return result.Append(expression, position, expression.Length - position).ToString();
        }

        private static string Translate(string expression, Match token, Stack<Level> brackets)
        {
            // a backslash is an escape character in the current version only
            if (token.Groups["text"].Success) return token.Value.Replace(@"\", @"\\");

            // two of them start a comment in the current version
            if (token.Groups["minus"].Success) return "- ";

            // .5 is a number in v4
            if (token.Groups["point"].Success) return "0.";

            // the only spelling of these operators in v4
            if (token.Value == "&&" || token.Value == "||")
            {
                brackets.Peek().EndOperand(expression, token);

                return token.Value == "&&" ? " AND " : " OR ";
            }

            if (token.Groups["operator"].Success) throw new LiteException(0, "v4 does not have its operator " + token.Value.ToUpperInvariant() + ".");

            if (token.Groups["dot"].Success) throw new LiteException(0, NO_FIELD);

            if (token.Groups["open"].Success) brackets.Push(new Level(expression, token.Index + 1));

            // a comparison
            if (token.Groups["end"].Success && "=!<>".Contains(token.Value)) brackets.Peek().IsBoolean = true;

            if (token.Value == ",")
            {
                brackets.Peek().EndExpression(expression, token);
                brackets.Peek().NextExpression();
            }

            if (token.Groups["open"].Success || token.Groups["end"].Success || token.Groups["value"].Success) return token.Value;

            var fields = string.Concat(token.Groups["field"].Captures.Cast<Capture>().Select(x => FormatField(x.Value)));

            if (token.Groups["root"].Success) return token.Groups["root"].Value + fields;

            // behind [*] or a filter starts a new expression, where a bracket would be an array and `null` a value
            var level = brackets.Pop();
            var isElement = Regex.IsMatch(expression.Substring(level.Start, token.Index - level.Start), @"^\s*-?\d+\s*$");

            level.EndExpression(expression, token);

            // (a = 1 || b = 2) and IS_NULL(a) are operands without a comparison of their own
            if (token.Value == ")" && brackets.Count > 0 && (level.IsCheck || (level.IsGroup && level.IsBoolean)))
            {
                brackets.Peek().IsBoolean = true;
                brackets.Peek().HasValue |= level.IsGroup && level.HasValue;
            }

            var needsCurrent = fields.StartsWith(".[", StringComparison.Ordinal) || _literal.IsMatch(fields) ||
                (level.IsPath && fields.Length == 0 && expression.ElementAtOrDefault(token.Index + 1) == '[');

            return token.Groups["close"].Value + (!isElement && needsCurrent ? ".@" : "") + fields;
        }

        /// <summary>
        /// What stands between two brackets. In the current version AND, OR and IIF fail if an operand is null, so some
        /// indexes would refuse documents that v4 accepts.
        /// </summary>
        private sealed class Level
        {
            // A comparison with a literal. If a field is missing next to it, && and || fail in v4 too. A comparison of
            // fields, IS_NULL(field) and a calculation have no value in v4 if all fields are missing.
            private const string LITERAL = @"(-?\d*\.?\d+|'[^']*'|true|false)";
            private static readonly Regex _literal = new Regex(@"^\s*" + LITERAL + @"\s*([=!<>]|$)|[=<>]\s*" + LITERAL + @"\s*$", RegexOptions.IgnoreCase);

            private readonly bool _isCondition;
            private int _operand;
            private bool _isFirst = true;
            private bool _hasOperator;
            private bool _hasField;

            public Level(string expression, int start)
            {
                var function = Regex.Match(expression.Substring(0, start), @"\b(\w+)\s*\($");

                _isCondition = string.Equals(function.Groups[1].Value, "IIF", StringComparison.OrdinalIgnoreCase);
                _operand = this.Start = start;

                this.IsCheck = function.Success && function.Groups[1].Value.StartsWith("IS_", StringComparison.OrdinalIgnoreCase);
                this.IsGroup = function.Success == false;
                this.IsPath = Regex.IsMatch(expression.Substring(0, start), @"[\w\-\$@\]]\[$");
            }

            public int Start { get; }
            public bool IsCheck { get; }
            public bool IsGroup { get; }

            // [0], [*] or a filter behind a field
            public bool IsPath { get; }

            // the current operand is a comparison
            public bool IsBoolean { get; set; }

            // one of the operands is a comparison with a literal
            public bool HasValue { get; set; }

            public void EndOperand(string expression, Match token)
            {
                var text = expression.Substring(_operand, token.Index - _operand);

                if ((this.IsBoolean || Regex.IsMatch(text, @"^\s*(true|false)\s*$", RegexOptions.IgnoreCase)) && _literal.IsMatch(text)) this.HasValue = true;

                _hasField |= this.IsBoolean == false;
                _hasOperator |= token.Value != "," && token.Groups["close"].Success == false;
                _operand = token.Index + token.Length;

                this.IsBoolean = false;
            }

            /// <summary>
            /// The expression ends at a comma or at the closing bracket
            /// </summary>
            public void EndExpression(string expression, Match token)
            {
                this.EndOperand(expression, token);

                this.IsBoolean = _hasField == false || this.HasValue;

                if (_hasOperator && this.IsBoolean == false) throw new LiteException(0, "No operand of `&&` or `||` is a comparison with a value, so it would fail for documents without these fields.");
                if (_isCondition && token.Value == "," && _isFirst && this.IsBoolean == false) throw new LiteException(0, "The condition of IIF is not a comparison, so it would fail for documents without this field.");
            }

            public void NextExpression()
            {
                _isFirst = _hasOperator = _hasField = this.IsBoolean = this.HasValue = false;
            }
        }

        private static string FormatField(string name)
        {
            if (name == "$") throw new LiteException(0, "The field name `$` is not supported in an expression.");

            return "." + BsonExpressionFormatter.PathField(name);
        }
    }
}
