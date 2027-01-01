using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace LiteDB.Engine
{
    /// <summary>
    /// Check the indexes of a v4 file before the upgrade creates them, and limit the time to compile all their expressions
    /// </summary>
    internal sealed class IndexCheckV7
    {
        private const int MAX_EXPRESSION_SYMBOLS = 300;

        // about 10 seconds, or 30 for the slowest operators. The most indexes that a file can have (255 x 15) stay below it with up to 11
        // symbols in each expression.
        private const int MAX_EXPRESSION_COST = 500000;

        // texts can have an escaped quote, and numbers can end with a dot
        private static readonly Regex _values = new Regex(@"'(?:\\.|[^'\\])*'|""(?:\\.|[^""\\])*""|(?<![\w.$])\d+\.?\d*", RegexOptions.CultureInvariant);
        private static readonly Regex _lostStep = new Regex(@"(?<=[\w$@\])])\.(?:[^\w\s*$\[]|\$(?![\w$])|\d|\z)", RegexOptions.CultureInvariant);

        private readonly HashSet<string> _expressions = new HashSet<string>();
        private readonly Dictionary<string, string> _refused = new Dictionary<string, string>();
        private int _expressionCost;
        private int _expressionParts;

        /// <summary>
        /// Tells why the upgrade cannot create an index, or creating it could take too long
        /// </summary>
        public bool TryCheck(string name, CollectionIndexV7 index, out string error)
        {
            // the engine does not keep an expression that throws
            if (_refused.TryGetValue(index.Expression, out error)) return false;

            // parsing a long damaged expression would take the time or the stack
            var symbols = index.Expression.Count(x => char.IsLetterOrDigit(x) == false);

            if (symbols > MAX_EXPRESSION_SYMBOLS)
            {
                error = "its expression is too complex";
                return false;
            }

            // each part of an expression is compiled with all parts in front of it
            var cost = _expressions.Contains(index.Expression) ? 0 : symbols * symbols;

            if (_expressionCost + cost > MAX_EXPRESSION_COST)
            {
                error = "the file has too many complex expressions";
                return false;
            }

            _expressionCost += cost;

            // the engine keeps the last 128 expressions and 1000 of their parts, and compiles others again
            if (_expressions.Contains(index.Expression) == false)
            {
                if (_expressionParts + symbols + 5 > 500)
                {
                    _expressions.Clear();
                    _expressionParts = 0;
                }

                _expressions.Add(index.Expression);
                _expressionParts += symbols + 5;
            }

            try
            {
                // a hostile file could make these run for minutes or fill the memory
                error = ExpressionGuardV7.FindReasonAgainst(index.Expression);

                if (error != null)
                {
                    _refused.Add(index.Expression, error);
                    return false;
                }

                var expression = BsonExpression.Create(index.Expression);

                if (name.IsWord() == false) error = "its name is not valid";
                else if (HasLostName(index.Expression, expression.Source)) error = $"`{ReportV7.Shorten(index.Expression)}` has a field whose name is not valid here";
                else if (expression.IsIndexable == false) error = $"`{ReportV7.Shorten(index.Expression)}` cannot be indexed";
                else if (expression.IsScalar == false && index.IsUnique) error = "an index with many keys for each document cannot be unique";
            }
            catch (Exception ex) when (ex is OutOfMemoryException == false)
            {
                error = ReportV7.Shorten(ex.Message);
                _refused.Add(index.Expression, error);
            }

            return error == null;
        }

        /// <summary>
        /// This version takes a path such as `$.8` for the whole document, which is too large for an index key, also as a part of an
        /// expression. The name can be damaged, or one that only v4 allows.
        /// </summary>
        private static bool HasLostName(string expression, string source) => source.Contains(".[\"\"]") || (source == "$" && expression.Trim() != "$") ||
            _lostStep.IsMatch(_values.Replace(expression, "0"));
    }
}
