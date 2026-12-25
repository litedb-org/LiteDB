using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            // Works only with a file of its own, as in 5.x. A caller's stream, :memory: and :temp: have none.
            if (!LiteDB.Client.Shared.NativeAdmission.IsFile(_settings)) return this.SkipRebuild(options);

            if (_host != null)
            {
                _monitor.EnsureWriteAllowed();
                return _host.Maintain(() =>
                {
                    var result = _host.Engine.Rebuild(options);
                    this.CopyHostServices();
                    return result;
                }, _lifetime);
            }
            if (_settings.ReadOnly) throw new IOException("Cannot rebuild a read-only database.");
            this.RequireAdmittedFile();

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

            var closeErrors = this.Close();
            if (_settings.SharedOneFile && (this.StorageUncertain || closeErrors.Count != 0))
                throw new AggregateException("Mapped rebuild refused after an unsuccessful storage close.", closeErrors);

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
            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            using var dispatch = TransactionContext.Dispatch(this);
            return this.Rebuild(null);
        }

        /// <summary>
        /// A database without a file is never rebuilt and answers 0, as in 5.x. A request for a change that only a
        /// rebuild makes is refused: the caller of a password change would take readable data for encrypted.
        /// </summary>
        private long SkipRebuild(RebuildOptions options)
        {
            if (options == null) return 0;

            var change =
                options.ResolvePassword(_settings.Password) != _settings.Password ? "password" :
                options.Collation != null && options.Collation.ToString() != this.Pragma(Pragmas.COLLATION).AsString ? "collation" :
                options.CompactStorage.HasValue && options.CompactStorage != _settings.CompactStorage ? "document storage" :
                null;
            if (change == null) return 0;

            throw new NotSupportedException(
                $"Rebuild cannot change the {change} of a database in a stream or in memory, and nothing was changed. " +
                "Copy the documents into a new database that is created with the settings you want.");
        }

        /// <summary>
        /// Fill current database with data inside file reader - run inside a transacion
        /// </summary>
        internal void RebuildContent(IFileReader reader)
        {
            // begin transaction and get TransactionID
            var transaction = _monitor.GetTransaction(true, false, out _);

            try
            {
                foreach (var collection in reader.GetCollections())
                {
                    // get snapshot, indexer and data services
                    var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, true);
                    var indexer = new IndexService(snapshot, _header.Pragmas.Collation, _disk.MAX_ITEMS_COUNT);
                    var data = new DataService(snapshot, _disk.MAX_ITEMS_COUNT);
                    var vectorService = new VectorIndexService(snapshot, _header.Pragmas.Collation);

                    // get all documents from current collection
                    var docs = reader.GetDocuments(collection);

                    // insert one-by-one
                    foreach (var doc in docs)
                    {
                        transaction.Safepoint();

                        this.InsertDocument(snapshot, doc, BsonAutoId.ObjectId, indexer, data, vectorService);
                    }

                    // first create all user indexes (exclude _id index)
                    foreach (var index in reader.GetIndexes(collection))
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
                            this.EnsureIndex(
                                collection,
                                index.Name,
                                BsonExpression.Create(index.Expression),
                                index.Unique);
                        }
                    }
                }

                transaction.Commit();

                _monitor.ReleaseTransaction(transaction);
            }
            catch (Exception ex)
            {
                this.Close(ex);

                throw;
            }
        }
    }
}
