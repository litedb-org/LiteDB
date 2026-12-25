using System.Linq.Expressions;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        // Set when a translated part refuses invalid text, so it may only be evaluated where the CLR does it.
        private bool _requiresText;

        /// <summary>
        /// COALESCE evaluates both sides. Text on the right is only parsed when the left side is null.
        /// </summary>
        private BsonExpression TranslateCoalesce(BinaryExpression node)
        {
            var left = Translate(node.Left);
            var outer = _requiresText;
            _requiresText = false;
            var right = Translate(node.Right);
            var parses = _requiresText;
            _requiresText |= outer;

            return parses && !left.IsVolatile ?
                Call("IIF", new[] { Group(Binary("!=", left, Constant(BsonValue.Null, _parameters), _context, _parameters)), left, right }, _context, _parameters) :
                Call("COALESCE", new[] { left, right }, _context, _parameters);
        }
    }
}
