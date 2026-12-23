using System.Collections.Generic;
using System.Linq.Expressions;

namespace LiteDB
{
    /// <summary>
    /// The value of an expression written only with constants: 123, "abc", [1, 2] or {"$guid": "..."}. Literal
    /// queries bring a new one each time, so it is evaluated here instead of being compiled and cached. Every
    /// execution returns what the compiled expression would: the same instance for a constant, and a new array
    /// or document from the same operator for the others, because callers may change those.
    /// </summary>
    internal sealed class BsonExpressionLiteral
    {
        private readonly BsonValue _constant;
        private readonly string[] _keys;
        private readonly BsonExpressionLiteral[] _items;

        private BsonExpressionLiteral(BsonValue constant, string[] keys, BsonExpressionLiteral[] items)
        {
            _constant = constant;
            _keys = keys;
            _items = items;
        }

        /// <summary>
        /// Returns null when the expression contains anything else than constants.
        /// </summary>
        public static BsonExpressionScalarDelegate TryCreate(Expression body)
        {
            var literal = TryRead(body);
            return literal == null ? (BsonExpressionScalarDelegate)null : literal.Execute;
        }

        private static BsonExpressionLiteral TryRead(Expression node)
        {
            if (node is ConstantExpression constant)
            {
                return constant.Value is BsonValue value ? new BsonExpressionLiteral(value, null, null) : null;
            }

            if (!(node is MethodCallExpression call)) return null;

            if (call.Method == BsonExpressionFactory._arrayInitMethod)
            {
                var items = TryReadItems(call.Arguments[0]);
                return items == null ? null : new BsonExpressionLiteral(null, null, items);
            }

            if (call.Method == BsonExpressionFactory._documentInitMethod)
            {
                var items = TryReadItems(call.Arguments[1]);
                var keys = items == null ? null : TryReadKeys(call.Arguments[0]);
                return keys == null ? null : new BsonExpressionLiteral(null, keys, items);
            }

            return null;
        }

        private static BsonExpressionLiteral[] TryReadItems(Expression node)
        {
            if (!(node is NewArrayExpression array)) return null;

            var items = new BsonExpressionLiteral[array.Expressions.Count];

            for (var i = 0; i < items.Length; i++)
            {
                items[i] = TryRead(array.Expressions[i]);
                if (items[i] == null) return null;
            }

            return items;
        }

        private static string[] TryReadKeys(Expression node)
        {
            if (!(node is NewArrayExpression array)) return null;

            var keys = new string[array.Expressions.Count];

            for (var i = 0; i < keys.Length; i++)
            {
                if (!(array.Expressions[i] is ConstantExpression constant)) return null;
                keys[i] = (string)constant.Value;
            }

            return keys;
        }

        private BsonValue Execute(IEnumerable<BsonDocument> source, BsonDocument root, BsonValue current, Collation collation, BsonDocument parameters)
        {
            return this.Evaluate();
        }

        private BsonValue Evaluate()
        {
            if (_items == null) return _constant;

            var values = new BsonValue[_items.Length];

            for (var i = 0; i < values.Length; i++)
            {
                values[i] = _items[i].Evaluate();
            }

            return _keys == null ? BsonExpressionOperators.ARRAY_INIT(values) : BsonExpressionOperators.DOCUMENT_INIT(_keys, values);
        }
    }
}
