using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB
{
    public partial class LiteDatabase
    {
        /// <summary>
        /// Renames legacy Turkish-culture field names in a typed collection and recreates its
        /// secondary indexes in one transaction.
        /// </summary>
        /// <param name="collectionName">The collection to migrate.</param>
        /// <param name="recreateIndexes">
        /// Recreate every secondary index using the current mapper's field names. Required when
        /// the collection has secondary indexes. The second argument contains the previous
        /// <c>$indexes</c> rows, including each index's name, expression, type and uniqueness.
        /// </param>
        /// <returns>The number of documents changed.</returns>
        public int MigrateLegacyFieldNames<T>(
            string collectionName,
            Action<ILiteCollection<T>, IReadOnlyList<BsonDocument>> recreateIndexes = null)
        {
            if (collectionName.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collectionName));
            if (typeof(T) == typeof(BsonDocument))
            {
                throw new ArgumentException("A typed collection is required to migrate mapped field names.", nameof(T));
            }
            if (!this.Mapper.HasLegacyFieldNameResolver)
            {
                throw new InvalidOperationException(
                    "Configure UseCamelCase, UseLowerCaseDelimiter, or ResolveLegacyFieldNames before migrating.");
            }

            if (!_engine.BeginTrans())
            {
                throw new InvalidOperationException("Field-name migration must run outside an existing transaction.");
            }

            try
            {
                var raw = this.GetCollection(collectionName);
                var collection = this.GetCollection<T>(collectionName);
                var indexes = GetIndexes(collectionName)
                    .Where(x => x["name"].AsString != "_id")
                    .ToArray();
                var changedCount = 0;

                foreach (var document in raw.FindAll())
                {
                    if (this.Mapper.MigrateLegacyFieldNames(document, typeof(T))) changedCount++;
                }

                if (changedCount == 0)
                {
                    if (!_engine.Commit()) throw new InvalidOperationException("Could not commit field-name migration.");
                    return 0;
                }

                if (indexes.Length > 0 && recreateIndexes == null)
                {
                    throw new InvalidOperationException(
                        "The collection has secondary indexes. Supply a callback that recreates every index using the current field names.");
                }

                foreach (var index in indexes)
                {
                    if (!raw.DropIndex(index["name"].AsString))
                    {
                        throw new InvalidOperationException($"Could not drop index '{index["name"].AsString}' for migration.");
                    }
                }

                var updatedCount = 0;
                foreach (var document in raw.FindAll())
                {
                    if (!this.Mapper.MigrateLegacyFieldNames(document, typeof(T))) continue;
                    if (!raw.Update(document))
                    {
                        throw new InvalidOperationException(
                            $"Document '{document["_id"]}' changed while its field names were being migrated.");
                    }
                    updatedCount++;
                }

                if (updatedCount != changedCount)
                {
                    throw new InvalidOperationException("The collection changed during field-name migration; no changes were committed.");
                }

                recreateIndexes?.Invoke(collection, indexes);

                var recreated = GetIndexes(collectionName);
                foreach (var index in indexes)
                {
                    var name = index["name"].AsString;
                    var replacement = recreated.FirstOrDefault(x => x["name"].AsString == name);

                    if (replacement == null ||
                        replacement["indexType"].AsInt32 != index["indexType"].AsInt32 ||
                        replacement["unique"].AsBoolean != index["unique"].AsBoolean)
                    {
                        throw new InvalidOperationException(
                            $"Index '{name}' was not recreated with its previous type and uniqueness constraint.");
                    }
                }

                if (!_engine.Commit()) throw new InvalidOperationException("Could not commit field-name migration.");
                return updatedCount;
            }
            catch
            {
                _engine.Rollback();
                throw;
            }
        }

        private BsonDocument[] GetIndexes(string collectionName)
        {
            return this.GetCollection("$indexes").FindAll()
                .Where(x => StringComparer.OrdinalIgnoreCase.Equals(x["collection"].AsString, collectionName))
                .ToArray();
        }
    }
}
