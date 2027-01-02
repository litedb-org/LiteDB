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
        /// After run, will re-open database. Also after a failure, when a complete database is at the live path.
        /// </summary>
        public long Rebuild(RebuildOptions options) => this.Rebuild(options, null);

        /// <summary><paramref name="rebuilt"/> runs when the rebuilt file is live, before it is opened.</summary>
        private long Rebuild(RebuildOptions options, Action rebuilt)
        {
            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            // Works only with a file of its own. An in-memory or temporary database ends with its engine: closing it loses it.
            if (!LiteDB.Client.Shared.NativeAdmission.IsFile(_settings)) return this.SkipRebuild(options);

            using var reports = LiteDB.Client.Shared.CloseReports.Defer();
            if (_host != null)
            {
                // A stopped or closed engine says why, before its disposed services do.
                this.EnsureWriteAllowed();
                return _host.Maintain(() => this.RebuildHost(options), _lifetime);
            }
            // Also storage that turned out to be read-only when it was opened, such as a LogStream that cannot be written.
            if (_settings.ReadOnly || _settings.ReadOnlyStorage) throw new IOException("Cannot rebuild a read-only database.");
            this.RequireAdmittedFile();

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
            // A failure or a Dispose can end the engine during that wait: say so.
            var state = _state;
            var entered = false;
            try
            {
                entered = _locker.EnterExclusive();
                _disk.RefuseForeignLogFile();
            }
            catch (Exception ex) when (state.ClosedCallError(ex) != null) { throw state.ClosedCallError(ex) ?? ex; }
            catch
            {
                if (entered) _locker.ExitExclusive();
                throw;
            }

            var closeErrors = this.Close();
            // A failure that stopped the engine ends its transactions, so it can let this call through the wait.
            // The files of an engine that a failure stopped are neither rebuilt nor opened again.
            state.ThrowIfStopped();
            state.FailedCloseSync = closeErrors.FirstOrDefault(NativeFileSync.IsFailedSync);
            if (_settings.SharedOneFile && (this.StorageUncertain || closeErrors.Count != 0))
            {
                this.ReportRefusedRebuild(closeErrors);
                throw new AggregateException("Mapped rebuild refused after an unsuccessful storage close.", closeErrors);
            }

            // The checkpoint of the close can stop with the journal of the data file's header in the log. A log file is
            // moved away with it, but in a caller's stream it would refuse every open of the replacement.
            if (_settings.LogStream != null && closeErrors.Count != 0)
            {
                this.ReportRefusedRebuild(closeErrors);
                throw new AggregateException("Rebuild cannot go on: the database with this LogStream did not close cleanly. " +
                    "The rebuild did not start, and the data file and the stream together still have every commit.", closeErrors);
            }

            long diff;
            ExceptionDispatchInfo failure = null; // thrown after the catch block, see NestingGuard
            try
            {
                this.PrepareCallerStreams(password);

                // return how many bytes of diference from original/rebuild version
                diff = new RebuildService(_settings).Rebuild(options, stored);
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
                // Still the old files: what closing them threw is not in this error.
                else this.ReportClose(closeErrors);
                failure = ExceptionDispatchInfo.Capture(ex);
                diff = 0;
            }

            failure?.Throw();

            // SharedEngine retains this same settings instance for subsequent opens.
            _settings.Password = password;
            _settings.Collation = collation;

            // re-open engine
            try
            {
                rebuilt?.Invoke();
                this.OpenExistingFile();
            }
            catch (Exception ex)
            {
                // The rebuild is done: whoever opens the file next needs the requested password and collation.
                ex.Data[RebuildService.LiveStateDataKey] = RebuildService.LiveStateReplacement;
                throw;
            }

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
            var rebuilt = false;
            // A callback of the caller, in a stream, can dispose this connection while its rebuild runs: the host
            // closes the core and gives the locks back when the rebuild ends, and this facade stays disposed.
            void Publish()
            {
                _host.RequireOpen();
                this.CopyHostServices();
            }
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                var result = core.Rebuild(options, () => { rebuilt = true; _host.RequireAdmittedFile(); });
                Publish();
                return result;
            }
            catch (Exception error)
            {
                core.ReopenAfterFailedRebuild(state, rebuilt, error, _host.RequireAdmittedFile, Publish);
                failure = ExceptionDispatchInfo.Capture(error);
            }
            failure.Throw();
            return 0;
        }

        /// <summary>
        /// <paramref name="closed"/> is the state this engine had when the rebuild began. The recovery marker and
        /// the admission decide whether the live path may be opened; <see cref="Rebuild(RebuildOptions)"/> has
        /// already matched the settings to the file that is there. An engine that stays closed leaves the facade
        /// the services it has: they carry the failure that later calls report.
        /// </summary>
        private void ReopenAfterFailedRebuild(EngineState closed, bool rebuilt, Exception error, Action requireAdmittedFile, Action publish)
        {
            // Refused before the close: the engine is still open. Stopped by a failure of its own: it stays stopped.
            if (!closed.ClosedByDispose) return;

            const string REOPEN = "Dispose every connection of this process to the database, then open it again. ";
            const string REBUILT = "The database was rebuilt, but could not be opened again. " + REOPEN + "It has the password and collation of the rebuild. " +
                "If its LogStream still holds commits, open it with an empty one: the data file has them all. ";
            LiteException failure;
            var callerLog = error.Data[RebuildService.CallerLogErrorDataKey] as string;
            if (rebuilt || callerLog != null)
            {
                // The rebuild itself succeeded, and opening its result is what failed, or emptying the caller's log before that.
                this.Close(error);
                error.Data[RebuildService.LiveStateDataKey] = RebuildService.LiveStateReplacement;
                failure = new LiteException(CodeOf(error), error,
                    REBUILT + "{0}", callerLog == null || callerLog == error.Message ? error.Message : error.Message + " " + callerLog);
            }
            else
            {
                // The installation can fail after the replacement is live, or have to leave it there.
                var replaced = error.Data[RebuildService.LiveStateDataKey] as string == RebuildService.LiveStateReplacement;
                try
                {
                    // The files read back complete from the cache, but nobody knows what the device has. Later commits
                    // would depend on it. A replacement that is live has syncs of its own, which succeeded.
                    if (closed.FailedCloseSync is Exception unsynced && !replaced)
                        throw new IOException("The files could not be synced before the rebuild. " + unsynced.Message, unsynced);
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
                        (replaced ? REBUILT : "Rebuild failed, and the database could not be opened again. " + REOPEN) +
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
        /// The engine's own log file is moved away and its sort file ends with it, but a caller's streams stay. What they
        /// hold was encrypted with the old password, so another one needs them empty. A log that still has commits
        /// is emptied after the installation: until the replacement is live, the original needs them. The engine is closed
        /// here, and nothing is installed yet: after a failure the caller of the rebuild opens the original again.
        /// </summary>
        private void PrepareCallerStreams(string password)
        {
            RebuildService.RequireFreeLogName(_settings);
            if (password == _settings.Password) return;
            if (_settings.LogStream != null && _settings.SharedLogIsEmpty()) Empty(_settings.LogStream, nameof(EngineSettings.LogStream));
            Empty(_settings.TempStream, nameof(EngineSettings.TempStream));
        }

        private static void Empty(Stream stream, string name)
        {
            if (stream == null) return;
            try
            {
                if (stream.Length == 0) return;
                stream.SetLength(0);
                stream.FlushToDisk();
            }
            catch (Exception error)
            {
                throw new IOException($"Rebuild cannot empty the {name} of this database, which a new password needs. " +
                    $"No file was changed. {error.Message}", error);
            }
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
                $"Rebuild cannot change the {change} of a database in a stream, ':memory:' or ':temp:', and nothing was changed. " +
                "Copy the documents into a new database that is created with the settings you want.");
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
