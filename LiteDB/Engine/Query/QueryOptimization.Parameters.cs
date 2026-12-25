using System.Linq;

namespace LiteDB.Engine
{
    internal partial class QueryOptimization
    {
        /// <summary>
        /// Rows can change while the query is open. Included documents can do so without a write snapshot of this collection.
        /// </summary>
        private bool TestsRowsAgain => _snapshot.Mode == LockMode.Write || _query.Includes.Count > 0;

        /// <summary>
        /// After the only row there is no other one to test. This is the condition of FindById.
        /// </summary>
        private static bool SelectsOneRow(BsonExpression condition) => condition.Type == BsonExpressionType.Equal &&
            condition.Left?.Source == "$._id" && condition.Right?.Type == BsonExpressionType.Parameter;

        /// <summary>
        /// Bind an expression to its own copy of its parameters, with their content if rows can be tested again
        /// </summary>
        private BsonExpression IsolateParameters(BsonExpression expression)
        {
            if (expression?.Parameters == null) return expression;

            var parameters = new BsonDocument();

            foreach (var parameter in expression.Parameters) parameters[parameter.Key] = this.TestsRowsAgain ? Copy(parameter.Value) : parameter.Value;

            return expression.Bind(parameters);

            BsonValue Copy(BsonValue value)
            {
                if (value.IsArray) return new BsonArray(value.AsArray.Select(Copy));
                if (value.IsBinary) return new BsonValue((byte[])value.AsBinary.Clone());
                if (value.IsVector) return new BsonVector((float[])value.AsVector.Clone());
                if (!value.IsDocument) return value;

                var document = new BsonDocument();
                foreach (var element in value.AsDocument) document[element.Key] = Copy(element.Value);
                return document;
            }
        }
    }
}
