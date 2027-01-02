using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Insert all documents in collection. If document has no _id, use AutoId generation.
        /// </summary>
        public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        {
            this.ValidatePublicDispatch();
            if (collection.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collection));
            if (docs == null) throw new ArgumentNullException(nameof(docs));

            return this.AutoTransaction(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, true);
                var count = 0;
                var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
                var vectorService = new VectorIndexService(snapshot, _header.Pragmas.Collation);

                LOG($"insert `{collection}`", "COMMAND");

                _state.CallerFailures.Track(docs).Consume(SecondaryFailure.InputRelease, doc =>
                {
                    _state.Validate();

                    transaction.Safepoint();

                    DocumentWriteCheck.Validate(doc);
                    this.RejectInvalidLocalTime(doc);

                    this.InsertDocument(snapshot, doc, autoId, indexer, data, vectorService);

                    count++;
                }, this.StopOnDamage);

                return count;
            });
        }

        /// <summary>
        /// Internal implementation of insert a document
        /// </summary>
        private void InsertDocument(Snapshot snapshot, BsonDocument doc, BsonAutoId autoId, IndexService indexer, DataService data, VectorIndexService vectorService, bool isRebuild = false)
        {
            // if no _id, use AutoId
            if (!doc.TryGetValue("_id", out var id))
            {
                doc["_id"] = id =
                    autoId == BsonAutoId.ObjectId ? new BsonValue(ObjectId.NewObjectId()) :
                    autoId == BsonAutoId.Guid ? new BsonValue(Guid.NewGuid()) :
                    this.GetSequence(snapshot, autoId);
            }
            else if (id.IsNumber && !isRebuild)
            {
                // update memory sequence of numeric _id
                this.SetSequence(snapshot, id);
            }

            // test if _id is a valid type
            if (id.IsNull || id.IsMinValue || id.IsMaxValue)
            {
                throw LiteException.InvalidDataType("_id", id);
            }

            _header.Pragmas.DateKeys.EnsureNewId(snapshot, indexer, id);

            // the new row does not belong to the result of a query that is already open in this transaction
            snapshot.BeforeInsertOrDropIndex();

            // storage in data pages - returns dataBlock address
            var dataBlock = data.Insert(doc);

            IndexNode last = null;

            // for each index, insert new IndexNode
            foreach (var index in snapshot.CollectionPage.GetCollectionIndexes())
            {
                if (index.IndexType != 0) continue;

                if (index.TryGetSingleKey(doc, _header.Pragmas.Collation, out var singleKey))
                {
                    last = indexer.AddNode(index, singleKey, dataBlock, last);
                    continue;
                }

                // for each index, get all keys (supports multi-key) - gets distinct values only
                // if index are unique, get single key only
                var keys = index.GetKeys(doc, _header.Pragmas.Collation);

                // do a loop with all keys (multi-key supported)
                foreach(var key in keys)
                {
                    // insert node
                    var node = indexer.AddNode(index, key, dataBlock, last);

                    last = node;
                }
            }

            foreach (var (vectorIndex, metadata) in snapshot.CollectionPage.GetVectorIndexes())
            {
                vectorService.Upsert(vectorIndex, metadata, doc, dataBlock);
            }
        }
    }
}