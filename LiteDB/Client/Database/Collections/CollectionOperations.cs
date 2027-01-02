using System;
using System.Collections.Generic;

namespace LiteDB
{
    /// <summary>What a collection does the same way with runtime and with source-generated mapping.</summary>
    internal static class CollectionOperations
    {
        /// <summary>
        /// Give the document to the engine without an "empty" ID, and set the ID that the engine generated.
        /// </summary>
        internal static IEnumerable<BsonDocument> WithGeneratedId<T>(T entity, BsonDocument doc, MemberMapper id, BsonAutoId autoId)
        {
            var removed = RemoveEmptyId(doc, id, autoId);

            yield return doc;

            // The engine resumes enumeration before committing, so setter failures roll back the transaction.
            if (removed)
            {
                id.Setter(entity, doc["_id"].RawValue);
            }
        }

        /// <summary>
        /// Remove document _id if contains a "empty" value (checks for autoId bson type)
        /// </summary>
        private static bool RemoveEmptyId(BsonDocument doc, MemberMapper member, BsonAutoId autoId)
        {
            if (member == null || !doc.TryGetValue("_id", out var id)) return false;

            // check if exists _autoId and current id is "empty"
            var isEmpty =
                (autoId == BsonAutoId.Int32 && (id.IsNull || (id.IsInt32 && id.AsInt32 == 0))) ||
                (autoId == BsonAutoId.ObjectId && (id.IsNull || (id.IsObjectId && id.AsObjectId == ObjectId.Empty))) ||
                (autoId == BsonAutoId.Guid && (id.IsNull || (id.IsGuid && id.AsGuid == Guid.Empty))) ||
                (autoId == BsonAutoId.Int64 && (id.IsNull || (id.IsInt64 && id.AsInt64 == 0)));
            if (!isEmpty) return false;

            if (member.Setter == null)
            {
                throw new LiteException(LiteException.PROPERTY_READ_WRITE,
                    "Cannot generate an auto ID for read-only member '{0}': it has no setter.", member.MemberName);
            }

            // Generated IDs are copied back as raw values, without mapper conversion.
            if (autoId == BsonAutoId.ObjectId && member.Setter == member.DefaultSetter &&
                !member.DataType.IsAssignableFrom(typeof(ObjectId)))
            {
                throw LiteException.DataTypeNotAssignable(member.DataType.FullName, typeof(ObjectId).FullName);
            }

            // in this cases, remove _id and set new value after
            doc.Remove("_id");
            return true;
        }

        /// <summary>
        /// Keep collection includes and paging local to this execution, including lazy enumeration, without mutating
        /// a caller's query.
        /// </summary>
        internal static Query WithPaging(Query query, IReadOnlyCollection<BsonExpression> includes, int skip, int limit)
        {
            if (includes.Count == 0 && skip == 0 && limit == int.MaxValue) return query;

            var executionQuery = new Query
            {
                Select = query.Select,
                GroupBy = query.GroupBy,
                Having = query.Having,
                Offset = skip != 0 ? skip : query.Offset,
                Limit = limit != int.MaxValue ? limit : query.Limit,
                ForUpdate = query.ForUpdate,
                VectorField = query.VectorField,
                VectorTarget = query.VectorTarget,
                VectorMaxDistance = query.VectorMaxDistance,
                VectorFilter = query.VectorFilter,
                VectorScore = query.VectorScore,
                Into = query.Into,
                IntoAutoId = query.IntoAutoId,
                ExplainPlan = query.ExplainPlan
            };
            // Match collection.Query().Include(...): collection-level parents
            // are expanded before includes supplied by the query definition.
            executionQuery.Includes.AddRange(includes);
            executionQuery.Includes.AddRange(query.Includes);
            executionQuery.Where.AddRange(query.Where);
            executionQuery.OrderBy.AddRange(query.OrderBy);
            return executionQuery;
        }
    }
}
