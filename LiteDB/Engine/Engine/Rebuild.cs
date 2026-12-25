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
            // Works only with a file of its own. An in-memory or temporary database ends with its engine: closing it loses it.
            if (!LiteDB.Client.Shared.NativeAdmission.IsFile(_settings)) return this.SkipRebuild(options);

            if (_host != null)
            {
                // A stopped or closed engine says why, before its disposed services do.
                this.EnsureWriteAllowed();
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
            // A failure or a Dispose can end the engine during that wait: say so.
            var state = _state;
            try { _locker.EnterExclusive(); }
            catch (Exception ex) when (state.ClosedCallError(ex) != null) { throw state.ClosedCallError(ex) ?? ex; }

            var closeErrors = this.Close();
            // A failure that stopped the engine ends its transactions, so it can let this call through the wait.
            // The files of an engine that a failure stopped are neither rebuilt nor opened again.
            state.ThrowIfStopped();
            if (_settings.SharedOneFile && (this.StorageUncertain || closeErrors.Count != 0))
                throw new AggregateException("Mapped rebuild refused after an unsuccessful storage close.", closeErrors);

            this.RequireEmptyCallerLog(password);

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
                    this.EmptyCallerLog(password != _settings.Password);
                    _settings.Password = password;
                    _settings.Collation = collation;
                }
                throw;
            }

            // SharedEngine retains this same settings instance for subsequent opens.
            this.EmptyCallerLog(password != _settings.Password);
            _settings.Password = password;
            _settings.Collation = collation;

            // re-open engine
            try { this.OpenExistingFile(); }
            catch (Exception ex)
            {
                // The rebuild is done: whoever opens the file next needs the requested password and collation.
                ex.Data[RebuildService.LiveStateDataKey] = RebuildService.LiveStateReplacement;
                throw;
            }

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
            // Another rebuild may have ended this engine while this one waited for the files.
            state.Validate();
            // Before the core closes: a rebuild would read, or create, a file this process never admitted.
            _host.RequireAdmittedFile();
            long result;
            try
            {
                result = core.Rebuild(options);
            }
            catch (Exception error)
            {
                core.ReopenAfterFailedRebuild(state, error, _host.RequireAdmittedFile, this.CopyHostServices);
                throw;
            }
            this.CopyHostServices();
            return result;
        }

        /// <summary>
        /// <paramref name="closed"/> is the state this engine had when the rebuild began. The recovery marker and
        /// the admission decide whether the live path may be opened; <see cref="Rebuild(RebuildOptions)"/> has
        /// already matched the settings to the file that is there. An engine that stays closed leaves the facade
        /// the services it has: they carry the failure that later calls report.
        /// </summary>
        private void ReopenAfterFailedRebuild(EngineState closed, Exception error, Action requireAdmittedFile, Action publish)
        {
            // Refused before the close: the engine is still open. Stopped by a failure of its own: it stays stopped.
            if (!closed.ClosedByDispose) return;

            const string REOPEN = "Dispose every connection of this process to the database, then open it again. ";
            LiteException failure;
            if (!ReferenceEquals(_state, closed))
            {
                // The rebuild itself succeeded, and opening its result is what failed.
                failure = new LiteException(CodeOf(error), error,
                    "The database was rebuilt, but could not be opened again. " + REOPEN + "{0}", error.Message);
            }
            else
            {
                try
                {
                    // A log sync that failed in the close is not repaired by reading the log back from the cache.
                    if (closed.Disk?.LogSyncFailure is Exception unsynced)
                        throw new IOException("The log could not be synced before the rebuild. " + unsynced.Message, unsynced);
                    // The marker explains a missing or half-installed file better than the admission does.
                    RebuildRecovery.EnsureAvailable(_settings);
                    requireAdmittedFile();
                    this.OpenExistingFile();
                    publish();
                    return;
                }
                catch (Exception reopenError)
                {
                    this.Close(reopenError);
                    failure = new LiteException(CodeOf(reopenError), new AggregateException(error, reopenError),
                        "Rebuild failed, and the database could not be opened again. " + REOPEN +
                        "Rebuild: {0} Reopen: {1}", error.Message, reopenError.Message);
                    // Wrapped: .NET Framework refuses an exception type here that is not serializable.
                    error.Data[RebuildService.ReopenErrorDataKey] = new AggregateException(reopenError);
                }
            }
            closed.RefuseCalls(failure);
            _state.RefuseCalls(failure);
        }

        /// <summary>
        /// Open the file a rebuild left at the live path. It is never created: a missing or empty file there is a
        /// failure. A virus scanner or sync client that looks at the new file is waited out, as for the marker.
        /// The close gave back a Shared engine's admission: without one it would not notice a replaced file.
        /// </summary>
        private void OpenExistingFile()
        {
            _settings.ExistingFileOnly = true;
            try
            {
                FileHelper.Exec(5, () =>
                {
                    _sharedAdmission = _settings.SharedAdmission?.Retain();
                    this.Open();
                });
            }
            finally { _settings.ExistingFileOnly = false; }
        }

        /// <summary>
        /// A log file is moved away with the original data file, a caller's log stream stays. With another password
        /// it would refuse to open, and emptying it could destroy the only copy of a commit the rebuild cannot read.
        /// The engine is closed here: the caller of the rebuild opens the original again.
        /// </summary>
        private void RequireEmptyCallerLog(string password)
        {
            if (_settings.LogStream == null || password == _settings.Password) return;
            if (_settings.CreateLogFactory().GetLength() == 0) return;
            throw new InvalidOperationException("Rebuild cannot change the password while the LogStream of this database " +
                "holds commits, and nothing was changed. Call Checkpoint() first.");
        }

        /// <summary>
        /// Remove what an encrypted log without commits still holds: its preamble, made for the old password.
        /// Whatever goes wrong here, the open that follows reports.
        /// </summary>
        private void EmptyCallerLog(bool passwordChanged)
        {
            if (_settings.LogStream == null || !passwordChanged) return;
            try { _settings.LogStream.SetLength(0); }
            catch (Exception) { }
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
        /// A database without a file is never rebuilt and answers 0, as 5.0.18 to 5.0.21 did for a caller's stream. A request for a
        /// change that only a rebuild makes is refused: the caller of a password change would take readable data for
        /// encrypted. Naming a document storage always asks for a change: the documents may be stored in either way.
        /// </summary>
        private long SkipRebuild(RebuildOptions options)
        {
            _state.Validate();
            if (options == null) return 0;

            var change =
                options.ResolvePassword(_settings.Password) != _settings.Password ? "password" :
                options.Collation != null && options.Collation.ToString() != this.Pragma(Pragmas.COLLATION).AsString ? "collation" :
                options.CompactStorage.HasValue ? "document storage" :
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
