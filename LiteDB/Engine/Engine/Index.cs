using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using LiteDB.Vector;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Read-only databases cannot create an index, but "ensure" of an index that already
        /// exists is a no-op and must keep working (common startup pattern).
        /// </summary>
        private bool EnsureIndexReadOnly(string collection, string name, BsonExpression expression, bool unique, VectorIndexOptions vector = null)
        {
            var exists = this.AutoReadTransaction(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Read, collection, false);
                var current = snapshot.CollectionPage?.GetCollectionIndex(name);

                if (current == null) return false;

                // same conflicts the writable path reports
                if (!IndexExpressionIdentity.WasStoredFor(current.Expression, expression, unique) || (vector != null && current.IndexType != 1)) throw LiteException.IndexAlreadyExist(name);
                if (vector == null) ThrowIfScalarIndexMismatch(current, name, unique);

                if (vector != null) snapshot.ThrowIfDamagedVectorMetadata();

                var metadata = vector == null ? null : snapshot.CollectionPage.GetVectorIndexMetadata(name);

                if (metadata != null && (metadata.Dimensions != vector.Dimensions || metadata.Metric != vector.Metric))
                {
                    throw new LiteException(0, $"Vector index '{name}' already exists with different options.");
                }

                return true;
            });

            if (exists == false) throw new NotSupportedException("Cannot create an index in a read-only database.");

            return false;
        }

        /// <summary>
        /// An existing index of the requested name and expression satisfies a scalar ensure only
        /// if it is a scalar index and gives the requested guarantee. A unique index satisfies a
        /// non-unique request; a non-unique one never satisfies a unique request.
        /// </summary>
        private static void ThrowIfScalarIndexMismatch(CollectionIndex current, string name, bool unique)
        {
            if (current.IndexType != 0) throw LiteException.IndexAlreadyExist(name);
            if (unique && !current.Unique) throw LiteException.IndexAlreadyExistNotUnique(name);
        }

        /// <summary>
        /// Create a new index (or do nothing if already exists) to a collection/field
        /// </summary>
        public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique)
        {
            this.ValidatePublicDispatch();
            if (collection.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collection));
            if (name.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(name));
            if (expression == null) throw new ArgumentNullException(nameof(expression));
            if (expression.IsIndexable == false) throw new ArgumentException("Index expressions must contains at least one document field. Used methods must be immutable. Parameters are not supported.", nameof(expression));

            if (name.Length > INDEX_NAME_MAX_LENGTH) throw LiteException.InvalidIndexName(name, collection, "MaxLength = " + INDEX_NAME_MAX_LENGTH);
            if (!name.IsWord()) throw LiteException.InvalidIndexName(name, collection, "Use only [a-Z$_]");
            if (name.StartsWith("$")) throw LiteException.InvalidIndexName(name, collection, "Index name can't start with `$`");
            if (expression.IsScalar == false && unique) throw new LiteException(0, "Multikey index expression do not support unique option");

            if (expression.Source == "$._id") return false; // always exists

            _state.Validate();
            if (_settings.ReadOnly) return this.EnsureIndexReadOnly(collection, name, expression, unique);

            return this.AutoTransaction(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, true);
                var collectionPage = snapshot.CollectionPage;
                var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);

                // check if index already exists
                var current = collectionPage.GetCollectionIndex(name);

                // if already exists, just exit
                if (current != null)
                {
                    // but if expression are different, throw error
                    if (!IndexExpressionIdentity.WasStoredFor(current.Expression, expression, unique)) throw LiteException.IndexAlreadyExist(name);

                    // Decided on the writer's view, under the collection write lock: a caller's
                    // read of `$indexes` can predate (or miss a pending) index of this name.
                    ThrowIfScalarIndexMismatch(current, name, unique);

                    return false;
                }

                LOG($"create index `{collection}.{name}`", "COMMAND");

                // create index head
                var index = indexer.CreateIndex(name, expression.ExactSource, unique);
                // later writes evaluate the stored text, so the first keys must come from it too
                var stored = index.BsonExpr;
                var count = 0u;
                var utcDate = IndexDateKind.IsIrrelevant(expression);

                // read all objects (read from PK index)
                foreach (var pkNode in new IndexAll("_id", LiteDB.Query.Ascending).Run(collectionPage, indexer))
                {
                    using (var reader = data.OpenReader(pkNode.DataBlock, utcDate))
                    {
                        var doc = data.ReadDocument(reader, expression.FieldsToRead, utcDate, pkNode.DataBlock).GetValue();

                        // first/last node in this document that will be added
                        IndexNode last = null;
                        IndexNode first = null;

                        // get values from expression in document
                        var keys = stored.GetIndexKeys(doc, _header.Pragmas.Collation);

                        // adding index node for each value
                        foreach (var key in keys)
                        {
                            _state.Validate();

                            // insert new index node
                            IndexNode node;
                            try
                            {
                                node = indexer.AddNode(index, key, pkNode.DataBlock, last);
                            }
                            catch (LiteException ex) when (ex.ErrorCode == LiteException.INDEX_DUPLICATE_KEY && utcDate && key.IsDateTime)
                            {
                                // the documents may have been written with local times: let the error explain what daylight saving does to them #2357
                                throw LiteException.IndexDuplicateKey(name, key, local: key.AsDateTime.ToLocalTime());
                            }

                            if (first == null) first = node;

                            last = node;

                            count++;
                        }

                        // fix single linked-list in pkNode
                        if (first != null)
                        {
                            last.SetNextNode(pkNode.NextNode);
                            pkNode.SetNextNode(first.Position);
                        }
                    }

                    transaction.Safepoint();
                }

                return true;
            });
        }

        /// <summary>
        /// Create a new vector index (or do nothing if already exists) for a collection/field.
        /// </summary>
        public bool EnsureVectorIndex(string collection, string name, BsonExpression expression, VectorIndexOptions options)
        {
            this.ValidatePublicDispatch();
            if (collection.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collection));
            if (name.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(name));
            if (expression == null) throw new ArgumentNullException(nameof(expression));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (expression.UsedFields.Count == 0) throw new ArgumentException("Vector index expressions must reference a document field.", nameof(expression));

            if (name.Length > INDEX_NAME_MAX_LENGTH) throw LiteException.InvalidIndexName(name, collection, "MaxLength = " + INDEX_NAME_MAX_LENGTH);
            if (!name.IsWord()) throw LiteException.InvalidIndexName(name, collection, "Use only [a-Z$_]");
            if (name.StartsWith("$")) throw LiteException.InvalidIndexName(name, collection, "Index name can't start with `$`");

            _state.Validate();
            if (_settings.ReadOnly) return this.EnsureIndexReadOnly(collection, name, expression, false, options);

            return this.AutoTransaction(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, true);
                var collectionPage = snapshot.CollectionPage;
                var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
                var vectorService = new VectorIndexService(snapshot, _header.Pragmas.Collation);

                var existing = collectionPage.GetCollectionIndex(name);
                var existingMetadata = collectionPage.GetVectorIndexMetadata(name);

                if (existing != null && existing.IndexType != 1)
                {
                    throw LiteException.IndexAlreadyExist(name);
                }

                if (existing != null && existingMetadata != null)
                {
                    if (!IndexExpressionIdentity.WasStoredFor(existing.Expression, expression, false))
                    {
                        throw LiteException.IndexAlreadyExist(name);
                    }

                    if (existingMetadata.Dimensions != options.Dimensions || existingMetadata.Metric != options.Metric)
                    {
                        throw new LiteException(0, $"Vector index '{name}' already exists with different options.");
                    }

                    return false;
                }

                LOG($"create vector index `{collection}.{name}`", "COMMAND");

                snapshot.RequireVectorVersion();
                var tuple = collectionPage.InsertVectorIndex(name, expression.ExactSource, options.Dimensions, options.Metric);

                foreach (var pkNode in new IndexAll("_id", LiteDB.Query.Ascending).Run(collectionPage, indexer))
                {
                    _state.Validate();

                    using (var reader = data.OpenReader(pkNode.DataBlock))
                    {
                        var doc = data.ReadDocument(reader, expression.FieldsToRead, false, pkNode.DataBlock).GetValue();
                        vectorService.Upsert(tuple.Index, tuple.Metadata, doc, pkNode.DataBlock);
                    }

                    transaction.Safepoint();
                }

                return true;
            });
        }

        /// <summary>
        /// Drop an index from a collection
        /// </summary>
        public bool DropIndex(string collection, string name)
        {
            this.ValidatePublicDispatch();
            if (collection.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(collection));
            if (name.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(name));

            if (name == "_id") throw LiteException.IndexDropId();

            return this.AutoTransaction(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, false);
                var col = snapshot.CollectionPage;
                var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
            
                // no collection, no index
                if (col == null) return false;
            
                // search for index reference
                var index = col.GetCollectionIndex(name);
            
                // no index, no drop
                if (index == null) return false;

                // an open query of this transaction may still have to read this index
                snapshot.BeforeInsertOrDropIndex();

                if (index.IndexType == 1)
                {
                    var metadata = col.GetVectorIndexMetadata(name);
                    if (metadata != null)
                    {
                        var vectorService = new VectorIndexService(snapshot, _header.Pragmas.Collation);
                        vectorService.Drop(metadata);
                    }

                    snapshot.CollectionPage.DeleteCollectionIndex(name);
                    return true;
                }

                _header.Pragmas.DateKeys.Examine(snapshot);

                // delete all data pages + indexes pages
                indexer.DropIndex(index);

                // remove index entry in collection page
                snapshot.CollectionPage.DeleteCollectionIndex(name);

                return true;
            });
        }
    }
}
