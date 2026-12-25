using System.Collections.Generic;
using System.Runtime.CompilerServices;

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

            foreach (var parameter in expression.Parameters) parameters[parameter.Key] = this.TestsRowsAgain ? CopyContent(parameter.Value) : parameter.Value;

            return expression.Bind(parameters);
        }

        /// <summary>
        /// Copy a value with its content. A condition need not use it, so it may contain itself or be nested to any depth.
        /// </summary>
        private static BsonValue CopyContent(BsonValue root)
        {
            Dictionary<BsonValue, BsonValue> copies = null;
            Queue<BsonValue> unfilled = null;

            var result = Copy(root);

            while (unfilled?.Count > 0)
            {
                var source = unfilled.Dequeue();
                var copy = copies[source];

                if (source.IsArray)
                {
                    foreach (var item in source.AsArray) copy.AsArray.Add(Copy(item));
                }
                else
                {
                    foreach (var element in source.AsDocument) copy.AsDocument[element.Key] = Copy(element.Value);
                }
            }

            return result;

            BsonValue Copy(BsonValue value)
            {
                if (value.IsBinary) return new BsonValue((byte[])value.AsBinary.Clone());
                if (value.IsVector) return new BsonVector((float[])value.AsVector.Clone());
                if (!value.IsArray && !value.IsDocument) return value;

                copies ??= new Dictionary<BsonValue, BsonValue>(new SameInstance());
                unfilled ??= new Queue<BsonValue>();

                if (!copies.TryGetValue(value, out var copy))
                {
                    copies[value] = copy = value.IsArray ? new BsonArray() : new BsonDocument();
                    unfilled.Enqueue(value);
                }

                return copy;
            }
        }

        private sealed class SameInstance : IEqualityComparer<BsonValue>
        {
            public bool Equals(BsonValue x, BsonValue y) => ReferenceEquals(x, y);

            public int GetHashCode(BsonValue value) => RuntimeHelpers.GetHashCode(value);
        }
    }
}
