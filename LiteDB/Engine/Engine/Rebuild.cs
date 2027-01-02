using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using LiteDB.Vector;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Implement a full rebuild database. Engine will be closed and re-created in another instance.
        /// A backup copy will be created with -backup extention. All data will be readed and re created in another database
        /// After run, will re-open database
        /// </summary>
        public long Rebuild(RebuildOptions options)
        {
            if (string.IsNullOrEmpty(_settings.Filename)) return 0; // works only with os file, as in 5.x

            if (_settings.ReadOnly) throw new IOException("Cannot rebuild a read-only database.");

            // Every omitted option keeps its current value; conflicting options fail before the engine closes.
            options = options ?? new RebuildOptions();
            var password = options.ResolvePassword(_settings.Password);

            var stored = new Collation(this.Pragma(Pragmas.COLLATION));
            var collation = options.Collation ?? stored;

            // Rebuild replaces the database files and all engine services. Wait for
            // existing transactions to finish and prevent a new one from being
            // admitted between that wait and Close(). Close disposes the old lock,
            // so this exclusive lease intentionally is not released here.
            if (_locker.IsInTransaction) throw LiteException.AlreadyExistsTransaction();
            _locker.EnterExclusive();

            var closeErrors = this.Close();
            if (closeErrors.Count > 0)
            {
                if (closeErrors.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(closeErrors[0]).Throw();
                }

                throw new AggregateException(closeErrors);
            }

            // run build service
            var rebuilder = new RebuildService(_settings);

            long diff;
            ExceptionDispatchInfo failure = null; // thrown after the catch block, see NestingGuard
            try
            {
                // return how many bytes of diference from original/rebuild version
                diff = rebuilder.Rebuild(options, stored);
            }
            catch (Exception ex)
            {
                // SharedEngine retains this settings instance after disposing the
                // failed inner engine. Match it to a replacement left at the live path.
                if (ex.Data[RebuildService.LiveStateDataKey] as string == RebuildService.LiveStateReplacement)
                {
                    _settings.Password = password;
                    _settings.Collation = collation;
                }
                failure = ExceptionDispatchInfo.Capture(ex);
                diff = 0;
            }

            failure?.Throw();

            // SharedEngine retains this same settings instance for subsequent opens.
            _settings.Password = password;
            _settings.Collation = collation;

            // re-open engine
            this.Open();

            _state.Disposed = false;

            return diff;
        }

        /// <summary>
        /// Implement a full rebuild database. A backup copy will be created with -backup extention. All data will be readed and re created in another database
        /// </summary>
        public long Rebuild()
        {
            return this.Rebuild(null);
        }

        /// <summary>
        /// Fill current database with data inside file reader - run inside a transacion. With a list of errors, an index
        /// that cannot hold a document is reported and left out: a damaged value must not cost all documents.
        /// </summary>
        internal void RebuildContent(IFileReader reader, IList<FileReaderError> errors = null, IDictionary<(string, string), FileReaderError> lostIndexes = null)
        {
            // begin transaction and get TransactionID
            var transaction = _monitor.GetTransaction(true, false, out _);
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard

            try
            {
                foreach (var collection in reader.GetCollections())
                {
                    // get snapshot, indexer and data services
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, true);
                    var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                    var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
                    var vectorService = new VectorIndexService(snapshot, _header.Pragmas.Collation);

                    var indexes = reader.GetIndexes(collection)
                        .Where(x => lostIndexes?.ContainsKey((collection, x.Name)) != true)
                        .Select(x => (Info: x, Stored: new CollectionIndex(0, x.IndexType, x.Name, x.Expression, x.Unique)))
                        .ToList();

                    // get all documents from current collection
                    var docs = reader.GetDocuments(collection);

                    // insert one-by-one
                    foreach (var doc in docs)
                    {
                        transaction.Safepoint();

                        this.InsertDocument(snapshot, doc, BsonAutoId.ObjectId, indexer, data, vectorService, isRebuild: true);

                        if (errors != null) indexes.RemoveAll(x => !this.CanIndex(x.Info, x.Stored, doc, errors));
                    }

                    // first create all user indexes (exclude _id index)
                    foreach (var (index, _) in indexes)
                    {
                        if (index.IndexType == 1)
                        {
                            this.EnsureVectorIndex(
                                collection,
                                index.Name,
                                BsonExpression.Create(index.Expression),
                                new VectorIndexOptions(index.VectorMetadata.Dimensions, index.VectorMetadata.Metric));
                        }
                        else
                        {
                            try
                            {
                                this.EnsureIndex(
                                    collection,
                                    index.Name,
                                    BsonExpression.Create(index.Expression),
                                    index.Unique);
                            }
                            catch (LiteException ex) when (ex.ErrorCode == LiteException.INDEX_DUPLICATE_KEY && lostIndexes != null)
                            {
                                // The failed operation rolled the whole transaction back: RebuildService starts again
                                lostIndexes[(collection, index.Name)] = LostIndex(index, collection, ex, $"two documents have the same key: {ex.Message}");
                                throw;
                            }
                        }
                    }
                }

                transaction.Commit();

                _monitor.ReleaseTransaction(transaction);
                return;
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);

                this.Close(ex);
            }

            failure.Throw();
        }

        private bool CanIndex(IndexInfo index, CollectionIndex stored, BsonDocument document, IList<FileReaderError> errors)
        {
            Exception failure;

            try
            {
                if (index.IndexType == 1)
                {
                    stored.BsonExpr.ExecuteScalar(stored.AsStored(document), _header.Pragmas.Collation);
                    return true;
                }

                if (stored.GetKeys(document, _header.Pragmas.Collation).All(IndexNode.IsValidKey)) return true;

                failure = LiteException.InvalidIndexKey("it has no valid key");
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex) || StorageDamage.IsEvaluationFailure(ex))
            {
                failure = ex;
            }

            errors.Add(LostIndex(index, index.Collection, failure, $"it cannot hold document {document["_id"]}: {failure.Message}"));

            return false;
        }

        private static FileReaderError LostIndex(IndexInfo index, string collection, Exception failure, string reason) => new FileReaderError
        {
            PageID = 0,
            Collection = collection,
            Message = $"Index '{index.Name}' of collection '{collection}' is not rebuilt, because {reason}",
            Exception = failure
        };
    }
}
