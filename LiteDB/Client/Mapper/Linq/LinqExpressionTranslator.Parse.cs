using System.Linq.Expressions;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        // Set when a translated part can refuse the query, for invalid text or a missing value, so it may only be evaluated where the CLR does it.
        private bool _isRefusable;

        /// <summary>
        /// COALESCE evaluates both sides. Text on the right is only parsed, and a missing value only missed, when the left side is null.
        /// </summary>
        private BsonExpression TranslateCoalesce(BinaryExpression node)
        {
            var left = Translate(node.Left);
            var outer = _isRefusable;
            _isRefusable = false;
            var right = Translate(node.Right);
            var parses = _isRefusable;
            _isRefusable |= outer;

            return parses && !left.IsVolatile ?
                Call("IIF", new[] { Group(Binary("!=", left, Constant(BsonValue.Null, _parameters), _context, _parameters)), left, right }, _context, _parameters) :
                Call("COALESCE", new[] { left, right }, _context, _parameters);
        }
    }
}
