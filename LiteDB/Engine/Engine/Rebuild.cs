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
        /// After run, will re-open database. Also after a failure, when a complete database is at the live path.
        /// </summary>
        public long Rebuild(RebuildOptions options)
        {
            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            if (string.IsNullOrEmpty(_settings.Filename)) return 0; // works only with os file, as in 5.x

            if (_host != null)
            {
                // A stopped or closed engine says why, before its disposed services do.
                _state.Validate();
                _monitor.EnsureWriteAllowed();
                return _host.Maintain(() => this.RebuildHost(options), _lifetime);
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
        /// Rebuild the core of this facade's host, inside its maintenance. A rebuild that fails after it closed
        /// the core opens the database it left at the live path again, so the facade keeps working.
        /// </summary>
        private long RebuildHost(RebuildOptions options)
        {
            var core = _host.Engine;
            var state = core._state;
            try
            {
                return core.Rebuild(options);
            }
            catch (Exception error)
            {
                core.ReopenAfterFailedRebuild(state, error, _host.EnsureAdmitted);
                throw;
            }
            finally
            {
                // A core that was never closed, or could not open again, keeps the services this facade has:
                // they carry its transactions, or the failure that later calls report.
                if (!ReferenceEquals(core._state, state) && !core._state.Closing) this.CopyHostServices();
            }
        }

        /// <summary>
        /// <paramref name="closed"/> is the state this engine had when the rebuild began. The recovery marker and
        /// the admission decide whether the live path may be opened; <see cref="Rebuild(RebuildOptions)"/> has
        /// already matched the settings to the file that is there.
        /// </summary>
        private void ReopenAfterFailedRebuild(EngineState closed, Exception error, Action ensureAdmitted)
        {
            // Refused before the close: the engine is still open. Stopped by a failure of its own: it stays stopped.
            if (!closed.ClosedByDispose) return;

            var reopenError = error;
            // Another state: the rebuild itself succeeded, and opening its result is what failed.
            if (ReferenceEquals(_state, closed))
            {
                try
                {
                    ensureAdmitted();
                    this.Open();
                    return;
                }
                catch (Exception ex)
                {
                    reopenError = ex;
                    error.Data[RebuildService.ReopenErrorDataKey] = ex;
                }
            }

            var failure = ReferenceEquals(reopenError, error)
                ? new LiteException(CodeOf(error), error,
                    "The database was rebuilt, but could not be opened again. Dispose and reopen the database before retrying. {0}", error.Message)
                : new LiteException(CodeOf(reopenError), new AggregateException(error, reopenError),
                    "Rebuild failed, and the database could not be opened again. Dispose and reopen the database before retrying. " +
                    "Rebuild: {0} Reopen: {1}", error.Message, reopenError.Message);
            closed.RefuseCalls(failure);
            _state.RefuseCalls(failure);
        }

        // Callers match on codes such as REBUILD_INCOMPLETE.
        private static int CodeOf(Exception error) => error is LiteException lite ? lite.ErrorCode : LiteException.ENGINE_DISPOSED;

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
