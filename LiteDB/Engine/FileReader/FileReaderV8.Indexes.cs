using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        /// <summary>
        /// Load all indexes for all collections
        /// </summary>
        private void LoadIndexes()
        {
            foreach (var collection in _collections)
            {
                var result = this.ReadPage(collection.Value, out var pageInfo);

                if (result.Fail)
                {
                    this.HandleError(result.Exception, pageInfo);
                    continue;
                }

                try
                {
                    var page = result.Value;
                    var collectionPage = new CollectionPage(page.Buffer);

                    var hasPrimaryKey = collectionPage.GetCollectionIndexes().Any(x => x.Name == "_id");

                    foreach (var index in collectionPage.GetCollectionIndexes())
                    {
                        if (index.Name == "_id") continue;

                        if (index.Slot == PRIMARY_KEY_SLOT && !hasPrimaryKey)
                        {
                            // The primary key with a damaged name, which every collection gets again
                            this.HandleError($"Index '{index.Name}' of collection '{collection.Key}' has the slot of the primary key and is not rebuilt", pageInfo);
                            continue;
                        }

                        try
                        {
                            ValidateIndex(index);
                        }
                        catch (LiteException ex) when (StorageDamage.IsDamage(ex))
                        {
                            this.HandleError(StorageDamage.Report(ex, $"Index '{index.Name}' of collection '{collection.Key}', which is not rebuilt,"), pageInfo);
                            continue;
                        }

                        var vector = index.IndexType == 1 ? collectionPage.GetVectorIndexMetadata(index.Name) : null;
                        if (index.IndexType == 1 && vector == null)
                        {
                            // Never rebuild a vector index as an ordinary one.
                            this.HandleError($"Vector index '{index.Name}' has no vector metadata and is not rebuilt.", pageInfo);
                            continue;
                        }

                        var info = new IndexInfo
                        {
                            Collection = collection.Key,
                            Name = index.Name,
                            Expression = index.Expression,
                            Unique = index.Unique,
                            IndexType = index.IndexType,
                            VectorMetadata = vector
                        };

                        if (_indexes.TryGetValue(collection.Key, out var indexInfos))
                        {
                            indexInfos.Add(info);
                        }
                        else
                        {
                            _indexes[collection.Key] = new List<IndexInfo> { info };
                        }
                    }
                }
                catch (Exception ex) when (StorageDamage.IsDamage(ex))
                {
                    this.HandleError(ex, pageInfo);
                }
            }
        }
    }
}
