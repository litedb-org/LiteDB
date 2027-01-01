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
            if (expression == null) return null;

            // the key of a group needs a document to be written to
            if (expression.Parameters == null) return expression.Bind(new BsonDocument());

            if (this.TestsRowsAgain) return expression.Bind(CopyContent(expression.Parameters));

            var parameters = new BsonDocument();

            foreach (var parameter in expression.Parameters) parameters[parameter.Key] = parameter.Value;

            return expression.Bind(parameters);
        }

        /// <summary>
        /// Copy parameters with their content. A condition need not use all of it, so a value may contain itself, be nested
        /// to any depth or be there many times: each array, document and buffer is copied once.
        /// </summary>
        private static BsonDocument CopyContent(BsonDocument parameters)
        {
            Dictionary<object, BsonValue> copies = null;
            Queue<BsonValue> unfilled = null;

            var result = new BsonDocument();

            foreach (var parameter in parameters) result[parameter.Key] = Copy(parameter.Value);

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
                var isContainer = value.IsArray || value.IsDocument;

                if (!isContainer && !value.IsBinary && !value.IsVector) return value;

                // several values can hold the same buffer
                var source = isContainer ? value : value.RawValue;

                copies ??= new Dictionary<object, BsonValue>(new SameInstance());

                if (copies.TryGetValue(source, out var copy)) return copy;

                if (isContainer)
                {
                    copy = value.IsArray ? new BsonArray() : new BsonDocument();
                    (unfilled ??= new Queue<BsonValue>()).Enqueue(value);
                }
                else
                {
                    copy = value.IsBinary ? new BsonValue((byte[])value.AsBinary.Clone()) : new BsonVector((float[])value.AsVector.Clone());
                }

                return copies[source] = copy;
            }
        }

        private sealed class SameInstance : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);

            int IEqualityComparer<object>.GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }
    }
}
