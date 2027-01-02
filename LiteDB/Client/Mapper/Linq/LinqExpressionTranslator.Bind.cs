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

        /// <summary>How a query converts the values it captures.</summary>
        internal enum CapturedMapping { Runtime, Document, Generated }

        internal static CapturedMapping GetCapturedMapping(bool generated, Type root) =>
            generated ? CapturedMapping.Generated : RejectsApplicationObjects(root) ? CapturedMapping.Document : CapturedMapping.Runtime;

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
            _parameters[name] = SerializeCaptured(_mapper, value, GetCapturedMapping(_useGeneratedMappers, _root.Type));
            return Parameter(name, _context, _parameters);
        }

        /// <summary>
        /// Converts a captured value. Translation and cached templates both use this, so that a query gets the same
        /// value, or the same refusal, from either of them. Strings keep their exact text whatever the mapper trims.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
            Justification = "Queries that carry no warning use SerializeGeneratedConstant or SerializeDocumentConstant; runtime serialization is reached only through annotated typed LINQ APIs.")]
        internal static BsonValue SerializeCaptured(BsonMapper mapper, object value, CapturedMapping mapping) =>
            value == null ? BsonValue.Null : value is BsonValue bson ? bson :
            value is string text ? new BsonValue(text) :
            mapping == CapturedMapping.Generated ? mapper.SerializeGeneratedConstant(value) :
            mapping == CapturedMapping.Document ? mapper.SerializeDocumentConstant(value) :
            mapper.Serialize(value.GetType(), value);
    }
}
