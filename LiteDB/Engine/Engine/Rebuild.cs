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

            var collation = options.Collation ?? new Collation(this.Pragma(Pragmas.COLLATION));

            // Rebuild replaces the database files and all engine services. Wait for
            // existing transactions to finish and prevent a new one from being
            // admitted between that wait and Close(). Close disposes the old lock,
            // so this exclusive lease intentionally is not released here.
            if (_locker.IsInTransaction) throw LiteException.AlreadyExistsTransaction();
            _locker.EnterExclusive();

            this.Close();

            // run build service
            var rebuilder = new RebuildService(_settings);

            long diff;
            try
            {
                // return how many bytes of diference from original/rebuild version
                diff = rebuilder.Rebuild(options, collation);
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
                throw;
            }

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
        /// Fill current database with data inside file reader - run inside a transacion.
        /// A duplicate key fails the rebuild, unless reportDuplicate is set: then the first document is kept
        /// and every other one is reported (see <see cref="RebuildDuplicates"/>)
        /// </summary>
        internal void RebuildContent(IFileReader reader, Action<FileReaderError> reportDuplicate = null)
        {
            // begin transaction and get TransactionID
            var transaction = _monitor.GetTransaction(true, false, out _);
            ExceptionDispatchInfo failure = null;

            try
            {
                var collections = reportDuplicate == null ? reader.GetCollections() :
                    RebuildDuplicates.GetCollections(reader);

                foreach (var collection in collections)
                {
                    // get snapshot, indexer and data services
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, true);
                    var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                    var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
                    var vectorService = new VectorIndexService(snapshot, _header.Pragmas.Collation);

                    var duplicates = reportDuplicate == null ? null :
                        new RebuildDuplicates(transaction, snapshot, indexer, data, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT,
                            reader.GetIndexes(collection), reportDuplicate, doc => (reader as FileReaderV7)?.GetOriginal(doc));

                    // get all documents from current collection
                    var docs = reader.GetDocuments(collection);

                    // insert one-by-one
                    foreach (var doc in docs)
                    {
                        transaction.Safepoint();

                        if (duplicates != null && !duplicates.Accept(doc)) continue;

                        duplicates?.CheckIndexes(doc);

                        this.InsertDocument(snapshot, doc, BsonAutoId.ObjectId, indexer, data, vectorService);
                    }

                    // first create all user indexes (exclude _id index)
                    foreach (var index in duplicates?.GetIndexes() ?? reader.GetIndexes(collection))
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
                            var created = this.EnsureIndex(
                                collection,
                                index.Name,
                                BsonExpression.Create(index.Expression),
                                index.Unique && duplicates == null);

                            if (created && index.Unique) duplicates?.RestoreUnique(index.Name);
                        }
                    }
                }

                transaction.Commit();

                _monitor.ReleaseTransaction(transaction);
            }
            catch (Exception ex)
            {
                // The stack is still in use here, and a deeply nested value can leave too little of it to close the engine
                failure = ExceptionDispatchInfo.Capture(ex);
            }

            if (failure != null)
            {
                this.Close(failure.SourceException);

                failure.Throw();
            }
        }
    }
}
