using System;
using System.Linq;
using System.Linq.Expressions;
using static LiteDB.BsonExpressionFactory;

namespace LiteDB
{
    internal sealed partial class LinqExpressionTranslator
    {
        /// <summary>
        /// Whether a query over this type is reachable without a trimming warning, so that it must not map a captured
        /// application object: BsonDocument collections, also when grouped, and the string-ID
        /// <see cref="LiteDatabase.FileStorage"/>.
        /// </summary>
        internal static bool RejectsApplicationObjects(Type root) =>
            root == typeof(BsonDocument) || root == typeof(LiteFileInfo<string>) ||
            (root.IsConstructedGenericType && root.GetGenericTypeDefinition() == typeof(IGrouping<,>) &&
                RejectsApplicationObjects(root.GetGenericArguments()[1]));

        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "Queries that carry no warning use SerializeGeneratedConstant or SerializeDocumentConstant; runtime serialization is reached only through annotated typed LINQ APIs.")]
        private BsonExpression Bind(object value, Expression origin = null)
        {
            if (value is FailedCapture failed) return this.Fail(failed);

            var wallClock = _comparesWallClock && origin != null && IsWallClock(origin);

            if (wallClock)
            {
                value = WallClock(value);
                WallClockBindings?.Add(Bindings.Count);
            }

            Bindings?.Add(origin);
            var name = "p" + _parameterIndex++;
            _parameters[name] = value == null ? BsonValue.Null : value is BsonValue bson ? bson :
                value is string text ? new BsonValue(text) :
                _useGeneratedMappers ? _mapper.SerializeGeneratedConstant(value) :
                RejectsApplicationObjects(_root.Type) ? _mapper.SerializeDocumentConstant(value) :
                _mapper.Serialize(value.GetType(), value);
            return Parameter(name, _context, _parameters);
        }
    }
}
