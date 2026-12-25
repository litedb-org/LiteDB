using System.Linq.Expressions;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "Generated and BsonDocument queries use SerializeGeneratedConstant; runtime serialization is reached only through annotated typed LINQ APIs.")]
        private BsonExpression Bind(object value, Expression origin = null)
        {
            Bindings?.Add(origin);
            var name = "p" + _parameterIndex++;
            _parameters[name] = value == null ? BsonValue.Null : value is BsonValue bson ? bson :
                value is string text ? new BsonValue(text) :
                _useGeneratedMappers || _root.Type == typeof(BsonDocument) ? _mapper.SerializeGeneratedConstant(value) :
                _mapper.Serialize(value.GetType(), value);
            return Parameter(name, _context, _parameters);
        }
    }
}
