using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Implements delete based on IDs enumerable
        /// </summary>
        public int Delete(string collection, IEnumerable<BsonValue> ids) => this.Delete(collection, ids, null);

        private int Delete(string collection, IEnumerable<BsonValue> ids, BsonExpression predicate)
        {
            this.ValidatePublicDispatch();
            if (collection.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collection));
            if (ids == null) throw new ArgumentNullException(nameof(ids));

            return this.AutoTransaction(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, false);
                var collectionPage = snapshot.CollectionPage;
                var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
                var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                var vectorService = new VectorIndexService(snapshot, _header.Pragmas.Collation);

                if (collectionPage == null) return 0;

                LOG($"delete `{collection}`", "COMMAND");

                var count = 0;

                _header.Pragmas.DateKeys.Examine(snapshot);

                // With outdated keys an _id can stand for a later row of the query that still produces the ids.
                var source = _state.CallerFailures.Track(ids);
                if (this.ComputedIndexesOutdated) source = source.ToList();

                source.Consume(SecondaryFailure.InputRelease, id =>
                {
                    // The source can have ended the transaction, and with it the snapshot.
                    transaction.Safepoint();

                    var pkNode = _header.Pragmas.DateKeys.FindPrimary(snapshot, indexer, id, predicate);

                    // if pk not found, go on with the next
                    if (pkNode == null) return;

                    _state.Validate();

                    // open queries of this transaction may still have to read this row or a neighbour
                    snapshot.BeforeDelete(pkNode.DataBlock);

                    foreach (var (_, metadata) in collectionPage.GetVectorIndexes())
                    {
                        vectorService.Delete(metadata, pkNode.DataBlock);
                    }

                    // remove object data
                    data.Delete(pkNode.DataBlock);

                    // delete all nodes (start in pk node)
                    indexer.DeleteAll(pkNode.Position);

                    count++;
                }, this.StopOnDamage);

                return count;
            });
        }

        /// <summary>
        /// Implements delete based on filter expression
        /// </summary>
        public int DeleteMany(string collection, BsonExpression predicate)
        {
            this.ValidatePublicDispatch();
            if (collection.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collection));

            // inside the transaction below, this error would roll back what the caller did before
            BsonExpression.RequireParameters(predicate);

            // Shared coordinated reads keep the established query/snapshot ownership path.
            if (!_settings.SharedMode && !_settings.DurableCommits && _header.Pragmas.IndexesOrdered && !this.ComputedIndexesOutdated && _settings.ReadTransform == null && !collection.StartsWith("$") &&
                PrimaryKeyDeleteRange.HasShape(predicate))
            {
                return this.DeleteRange(collection, predicate);
            }

            // do optimization for when using "_id = value" key
            if (predicate != null &&
                predicate.Type == BsonExpressionType.Equal && 
                predicate.Left.Type == BsonExpressionType.Path && 
                predicate.Left.Source == "$._id" && 
                predicate.Right.IsValue)
            {
                var id = predicate.Right.Execute(_header.Pragmas.Collation).First();

                using var dispatch = TransactionContext.Dispatch(this);
                return this.Delete(collection, new BsonValue[] { id });
            }
            else
            {
                return this.DeleteManyViaQuery(collection, predicate);
            }
        }

        private int DeleteManyViaQuery(string collection, BsonExpression predicate)
        {
            IEnumerable<BsonValue> getIds()
            {
                // this is intresting: if _id returns an document (like in FileStorage) you can't run direct _id
                // field because "reader.Current" will return _id document - but not - { _id: [document] }
                // create inner document to ensure _id will be a document
                var query = new Query { Select = "{ i: _id }", ForUpdate = true };

                if(predicate != null)
                {
                    query.Where.Add(predicate);
                }

                // The caller's transform is for documents that are returned. Here it could change the ID, or the
                // collection while it is read.
                query.SkipReadTransform = true;

                using (TransactionContext.Dispatch(this))
                {
                    foreach (var value in new QueryResults<BsonValue>(() => this.Query(collection, query), current => current["i"], this.StopOnDamage))
                    {
                        if (value != BsonValue.Null)
                        {
                            yield return value;
                        }
                    }
                }
            }

            using var dispatch = TransactionContext.Dispatch(this);
            return this.Delete(collection, getIds(), predicate);
        }

        private int DeleteRange(string collection, BsonExpression predicate)
        {
            return this.AutoTransaction(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, false);
                var page = snapshot.CollectionPage;
                if (page == null) return 0;
                // Evaluate bindings only after admission and collection lookup, just
                // as the query path does (including its missing-collection behavior).
                if (!PrimaryKeyDeleteRange.TryCreate(predicate, _header.Pragmas.Collation, out var range))
                    return this.DeleteManyViaQuery(collection, predicate);
                var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
                var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                var vectors = new VectorIndexService(snapshot, _header.Pragmas.Collation);
                var count = 0;
                foreach (var position in range.DeletePositions(indexer, page.PK))
                {
                    _state.Validate();
                    var node = indexer.GetNode(position);

                    // open queries of this transaction may still have to read this row or a neighbour
                    snapshot.BeforeDelete(node.DataBlock);

                    foreach (var (_, metadata) in page.GetVectorIndexes())
                    {
                        vectors.Delete(metadata, node.DataBlock);
                    }
                    data.Delete(node.DataBlock);
                    indexer.DeleteAll(position);
                    transaction.Safepoint();
                    count++;
                }
                return count;
            });
        }
    }
}
