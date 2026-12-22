using System.Linq.Expressions;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        private BsonExpression Bind(object value, Expression origin = null)
        {
            Bindings?.Add(origin);
            var name = "p" + _parameterIndex++;
            _parameters[name] = SerializeCaptured(_mapper, value, _useGeneratedMappers || _root.Type == typeof(BsonDocument));
            return Parameter(name, _context, _parameters);
        }

        /// <summary>
        /// Converts a captured value. Translation and cached templates both use this, so that a query gets the same
        /// value, or the same refusal, from either of them. Strings keep their exact text whatever the mapper trims.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "Generated and BsonDocument queries use SerializeGeneratedConstant; runtime serialization is reached only through annotated typed LINQ APIs.")]
        internal static BsonValue SerializeCaptured(BsonMapper mapper, object value, bool withoutModelMapping) =>
            value == null ? BsonValue.Null : value is BsonValue bson ? bson :
            value is string text ? new BsonValue(text) :
            withoutModelMapping ? mapper.SerializeGeneratedConstant(value) : mapper.Serialize(value.GetType(), value);
    }
}
