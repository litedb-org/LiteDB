using System;
using System.Collections.Generic;
using System.Linq;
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

                foreach (var id in source)
                {
                    // The source can have ended the transaction, and with it the snapshot.
                    transaction.Safepoint();

                    var pkNode = _header.Pragmas.DateKeys.FindPrimary(snapshot, indexer, id, predicate);

                    // if pk not found, continue
                    if (pkNode == null) continue;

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
                }

                return count;
            });
        }

        /// <summary>
        /// Implements delete based on filter expression
        /// </summary>
        public int DeleteMany(string collection, BsonExpression predicate)
        {
            if (collection.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collection));

            // inside the transaction below, this error would roll back what the caller did before
            BsonExpression.RequireParameters(predicate);

            // do optimization for when using "_id = value" key
            if (predicate != null &&
                predicate.Type == BsonExpressionType.Equal && 
                predicate.Left.Type == BsonExpressionType.Path && 
                predicate.Left.Source == "$._id" && 
                predicate.Right.IsValue)
            {
                var id = predicate.Right.Execute(_header.Pragmas.Collation).First();

                return this.Delete(collection, new BsonValue[] { id });
            }
            else
            {
                IEnumerable<BsonValue> getIds()
                {
                    // this is intresting: if _id returns an document (like in FileStorage) you can't run direct _id
                    // field because "reader.Current" will return _id document - but not - { _id: [document] }
                    // create inner document to ensure _id will be a document
                    var query = new Query { Select = "{ i: _id }", ForUpdate = true };

                    // The caller's transform is for documents that are returned. Here it could change the ID, or the
                    // collection while it is read.
                    query.SkipReadTransform = true;

                    if(predicate != null)
                    {
                        query.Where.Add(predicate);
                    }

                    using (var reader = this.Query(collection, query))
                    {
                        while (reader.Read())
                        {
                            var value = reader.Current["i"];

                            if (value != BsonValue.Null)
                            {
                                yield return value;
                            }
                        }
                    }
                }

                return this.Delete(collection, getIds(), predicate);
            }
        }
    }
}
