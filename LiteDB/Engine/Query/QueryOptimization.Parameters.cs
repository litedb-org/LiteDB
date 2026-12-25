using System.Linq;

namespace LiteDB.Engine
{
    internal partial class QueryOptimization
    {
        /// <summary>
        /// Bind an expression to its own copy of its parameters
        /// </summary>
        private static BsonExpression IsolateParameters(BsonExpression expression)
        {
            if (expression?.Parameters == null) return expression;

            var parameters = new BsonDocument();

            foreach (var parameter in expression.Parameters) parameters[parameter.Key] = Copy(parameter.Value);

            return expression.Bind(parameters);

            BsonValue Copy(BsonValue value)
            {
                if (value.IsArray) return new BsonArray(value.AsArray.Select(Copy));
                if (!value.IsDocument) return value;

                var document = new BsonDocument();
                foreach (var element in value.AsDocument) document[element.Key] = Copy(element.Value);
                return document;
            }
        }
    }
}
