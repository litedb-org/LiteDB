using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// [ThreadSafe]
    /// </summary>
    internal partial class RebuildService
    {
        /// <summary>
        /// Exception.Data key on a failed installation: which database the rollback left at the live path.
        /// </summary>
        internal const string LiveStateDataKey = "LiteDB.Rebuild.LiveState";
        internal const string RollbackErrorsDataKey = "LiteDB.Rebuild.RollbackErrors";

        /// <summary>Exception.Data key on a failed rebuild: why the engine could not open the live database again.</summary>
        internal const string ReopenErrorDataKey = "LiteDB.Rebuild.ReopenError";

        /// <summary>The original data file and WAL are back at their live paths.</summary>
        internal const string LiveStateOriginal = "original-restored";

        /// <summary>The completed replacement is live; the original pair stays at the backup paths.</summary>
        internal const string LiveStateReplacement = "replacement-published";

        /// <summary>
        /// Two or more rollback steps failed. The live path is missing or holds the original data
        /// without its WAL; the complete copies are in the -backup and -temp files and the
        /// recovery marker keeps the database from being opened.
        /// </summary>
        internal const string LiveStateIncomplete = "incomplete";

        private const int ReplacementDeleteTimeoutSeconds = 5;

        // A program that inspects a new file (virus scanner, sync client, backup) blocks its rename on Windows when it
        // does not share deletion. The installation gives up after a while; the undo has nothing to fall back on.
        private const int MoveTimeoutSeconds = 5;
        // For the renames of the undo and the marker: neither may give up on a refusal that ends by itself.
        internal const int DeniedTimeoutSeconds = 2;
        internal const int DefaultUndoTimeoutSeconds = 30;
#if DEBUG || TESTING
        internal static int UndoTimeoutSeconds = DefaultUndoTimeoutSeconds; // tests shorten it
#else
        private const int UndoTimeoutSeconds = DefaultUndoTimeoutSeconds;
#endif

#if DEBUG || TESTING
        internal static Action<string> SimulateInstallFailure;

        // Each try to rename (source, target), to delete (file, null) and to lock the replacement (file, ""), so that a
        // test can refuse it as a sharing violation does.
        internal static Action<string, string> SimulateMoveFailure;
#endif
        private readonly EngineSettings _settings;
        private readonly int _fileVersion;

        public RebuildService(EngineSettings settings)
        {
            _settings = settings;
            RebuildRecovery.EnsureAvailable(settings);

            // test for prior version
            var bufferV7 = this.ReadFirstBytes(false);
            if (FileReaderV7.IsVersion(bufferV7))
            {
                _fileVersion = 7;
                return;
            }

            // open, read first 16kb, and close data file
            var buffer = this.ReadFirstBytes();

            // test for valid reader to use
            _fileVersion = FileReaderV8.IsVersion(buffer) ?
                buffer[HeaderPage.P_FILE_VERSION] : throw LiteException.InvalidDatabase();
        }

        public long Rebuild(RebuildOptions options, Collation currentCollation = null)
        {
            var maintenance = _settings.SharedMaintenance?.Invoke();
            Exception failure = null;
            try { return this.RebuildFile(options, currentCollation); }
            catch (Exception error) { failure = error; throw; }
            finally
            {
                // The caller needs the rebuild's own error: it also says which file is live now (#2803).
                try { maintenance?.Dispose(); }
                catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
            }
        }

        private long RebuildFile(RebuildOptions options, Collation currentCollation)
        {
            RequireFreeLogName(_settings);
            this.RequireWritableCallerLog();
            var backupFilename = FileHelper.GetSuffixFile(_settings.Filename, "-backup", true);
            var backupLogFilename = FileHelper.GetSuffixFile(FileHelper.GetLogFile(_settings.Filename), "-backup", true);
            var tempFilename = FileHelper.GetFreeDatabaseFile(_settings.Filename, "-temp");
            string callerLog = null;

            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            int lostIndexes;
            do
            {
                failure = null;
                lostIndexes = options.LostIndexes?.Count ?? 0;
                try
                {
                    this.BuildReplacement(tempFilename, options, currentCollation);
                }
                catch (Exception buildException)
                {
                    DiscardReplacement(tempFilename, buildException);
                    failure = ExceptionDispatchInfo.Capture(buildException);
                }
            }
            while (failure != null && options.LostIndexes?.Count > lostIndexes);

            failure?.Throw();

            try { callerLog = this.BackupCallerLog(); }
            catch (Exception backupException)
            {
                DiscardReplacement(tempFilename, backupException);
                throw;
            }

            // Names of files that do not exist, for the moves of a log file. A one-file recovery record relies on that.
            if (callerLog != null) backupLogFilename = FileHelper.GetSuffixFile(FileHelper.GetLogFile(_settings.Filename), "-backup", true);
            long difference;
            try { difference = this.Install(backupFilename, backupLogFilename, tempFilename, callerLog); }
            catch (Exception error) when (_settings.LogStream != null)
            {
                this.SettleCallerLog(callerLog, error);
                throw;
            }
            this.EmptyCallerLog();
            return difference;
        }

        /// <summary>
        /// Read everything the file reader can recover into a new, checkpointed database file.
        /// </summary>
        private void BuildReplacement(string tempFilename, RebuildOptions options, Collation currentCollation)
        {
            var compactStorage = options.CompactStorage ?? _settings.CompactStorage;

            // Every attempt reports what it finds. The caller can also retry a failed rebuild with the same options.
            options.Errors.Clear();
            foreach (var lost in options.LostIndexes?.Values ?? Enumerable.Empty<FileReaderError>()) options.Errors.Add(lost);

            using (var reader = _fileVersion == 7 ?
                new FileReaderV7(_settings) :
                (IFileReader)new FileReaderV8(_settings, options.Errors)
                {
                    Collation = options.Collation ?? currentCollation ?? Collation.Default,
                    SourceCollation = currentCollation ?? Collation.Default
                })
            {
                // open file reader and ready to import to new temp engine instance
                reader.Open();

                // Unix: the replacement and its log have the rights of the data file before they hold any data.
                LiteDB.Client.Shared.DatabaseFileRights.Create(tempFilename, _settings.Filename);

                // open new engine to recive all data readed from FileReader
                using (var engine = new LiteEngine(new EngineSettings
                {
                    Filename = tempFilename,
                    RebuildCandidate = true,
                    // The candidate is on the database's storage and takes its admission route, also the opt-in (D-23).
                    Admission = _settings.Admission,
                    CompactStorage = compactStorage,
                    Collation = options.Collation ?? currentCollation,
                    Password = options.ResolvePassword(_settings.Password),
                }))
                {
                    // copy all database to new Log file with NO checkpoint during all rebuild
                    engine.Pragma(Pragmas.CHECKPOINT, 0);

                    // rebuild all content from reader into new engine
                    engine.RebuildContent(reader, _fileVersion == 7 ? null : options.Errors, _fileVersion == 7 ? null : options.LostIndexes);

                    var pragmas = reader.GetPragmas();

                    // insert error report
                    if (options.IncludeErrorReport && options.Errors.Count > 0)
                    {
                        InsertErrorReport(engine, options);
                    }

                    // update pragmas
                    engine.Pragma(Pragmas.CHECKPOINT, pragmas[Pragmas.CHECKPOINT]);
                    engine.Pragma(Pragmas.TIMEOUT, pragmas[Pragmas.TIMEOUT]);
                    engine.RestoreLimitSize(pragmas[Pragmas.LIMIT_SIZE]);
                    engine.Pragma(Pragmas.UTC_DATE, pragmas[Pragmas.UTC_DATE]);
                    engine.Pragma(Pragmas.USER_VERSION, pragmas[Pragmas.USER_VERSION]);

                    // after rebuild, copy log bytes into data file
                    engine.Checkpoint();
                }
            }

        }

        /// <summary>
        /// The report must not cost the documents, for example when the list of collections has no space for one more.
        /// </summary>
        private static void InsertErrorReport(LiteEngine engine, RebuildOptions options)
        {
            // A collection of this name can have other ids already
            foreach (var autoId in new[] { BsonAutoId.Int32, BsonAutoId.ObjectId })
            {
                try
                {
                    engine.Insert("_rebuild_errors", options.GetErrorReport(), autoId);
                    return;
                }
                catch (LiteException ex) when (ex.ErrorCode != LiteException.INVALID_DATAFILE_STATE)
                {
                    LOG($"the report of the rebuild was not stored: {ex.Message}", "ERROR");
                }
            }

            EngineDiagnostics.Warn($"The rebuild could not store its {options.Errors.Count} reports in the collection _rebuild_errors. " +
                "The original file is kept as the backup.");
        }

        /// <summary>
        /// Publish the completed replacement at the live path, keeping the original data file and
        /// WAL as backups. On failure roll back to a complete database or leave access guarded.
        /// </summary>
        internal long Install(string backupFilename, string backupLogFilename, string tempFilename, string callerLog = null)
        {
            LiteDB.Client.Shared.NativeAdmission.Replacement replacement = null;
            try
            {
                // This opens the new file (on Unix for writing), which a program that inspects it may not share.
                System.Runtime.ExceptionServices.ExceptionDispatchInfo refused = null;
                FileHelper.Exec(MoveTimeoutSeconds, () =>
                {
                    Simulate(tempFilename, "");
                    try { replacement = LiteDB.Client.Shared.NativeAdmission.LockReplacement(_settings, tempFilename); }
                    catch (LiteDB.Client.Shared.AdmissionConflictException error)
                    {
                        refused = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error);
                    }
                });
                refused?.Throw();
            }
            catch (Exception error)
            {
                DiscardReplacement(tempFilename, error);
                throw;
            }
            using var admission = replacement;
            try
            {
                var difference = this.InstallLocked(backupFilename, backupLogFilename, tempFilename, callerLog);
                admission.Published = true;
                return difference;
            }
            catch (Exception error)
            {
                admission.PrimaryFailure = error;
                throw;
            }
        }

        private long InstallLocked(string backupFilename, string backupLogFilename, string tempFilename, string callerLog)
        {
            // Read metadata before installation, so no fallible work separates the
            // completed replacement from the caller updating its engine settings.
            var difference = new FileInfo(_settings.Filename).Length - new FileInfo(tempFilename).Length;

            // if log file exists, rename as backup file
            var logFile = FileHelper.GetLogFile(_settings.Filename);

            var movedLog = false;
            var movedSource = false;
            var candidateIsLive = false;
            // Whether every later directory sync has to succeed: the first one shows if the storage has any.
            bool syncs;
            // Persist the guard before the first rename. Recovery must not depend
            // on being able to write a marker after filesystem operations fail.
            try
            {
                syncs = RebuildRecovery.Begin(_settings, backupFilename, backupLogFilename, tempFilename, callerLog);
            }
            catch (Exception markerException)
            {
                // No database file has moved, so the replacement will never be published.
                DiscardReplacement(tempFilename, markerException);
                throw;
            }

            try
            {
#if DEBUG || TESTING
                Reachability.FaultPoint("before-log-backup");
                SimulateInstallFailure?.Invoke("before-log-backup");
#endif
                // An original WAL that stays live would be replayed over the replacement, so
                // "could not look" must fail the installation instead of reading as "no WAL".
                if (FileHelper.ExistsOrThrow(logFile))
                {
                    Move(logFile, backupLogFilename, MoveTimeoutSeconds);
                    movedLog = true;
                    RebuildRecovery.Sync(_settings.Filename, syncs);
                }
#if DEBUG || TESTING
                Reachability.FaultPoint("after-log-backup");
                SimulateInstallFailure?.Invoke("after-log-backup");
                Reachability.FaultPoint("before-source-backup");
                SimulateInstallFailure?.Invoke("before-source-backup");
#endif

                // the replacement keeps the rights of the file it replaces, whoever rebuilds
                LiteDB.Client.Shared.DatabaseFileRights.Copy(tempFilename, _settings.Filename);

                // rename source filename to backup name
                Move(_settings.Filename, backupFilename, MoveTimeoutSeconds);
                movedSource = true;
                RebuildRecovery.Sync(_settings.Filename, syncs);
#if DEBUG || TESTING
                Reachability.FaultPoint("after-source-backup");
                SimulateInstallFailure?.Invoke("after-source-backup");
                Reachability.FaultPoint("before-temp-install");
                SimulateInstallFailure?.Invoke("before-temp-install");
#endif

                // rename temp file into filename
                Move(tempFilename, _settings.Filename, MoveTimeoutSeconds);
                candidateIsLive = true;
                RebuildRecovery.Sync(_settings.Filename, syncs);
#if DEBUG || TESTING
                Reachability.FaultPoint("after-temp-install");
                SimulateInstallFailure?.Invoke("after-temp-install");
#endif
                RebuildRecovery.Complete(_settings.Filename, syncs, finished: _settings.SharedOneFile);
            }
            catch (Exception installException)
            {
                if (installException.Data[MappedRebuildRecovery.RemovedMarkerKey] is bool removed && removed)
                {
                    installException.Data[LiveStateDataKey] = LiveStateReplacement;
                    throw;
                }
                var rollbackErrors = new List<Exception>();
                var sourceIsLive = !movedSource;
                var logIsLive = !movedLog;
                // One limit for all renames, by the clock of FileHelper.Exec; each is tried at least once.
                var limit = DateTime.UtcNow.AddSeconds(UndoTimeoutSeconds);
                int Left() => (int)Math.Ceiling(Math.Max(0, (limit - DateTime.UtcNow).TotalSeconds));

                TryRollback(() =>
                {
#if DEBUG || TESTING
                    Reachability.FaultPoint("before-candidate-rollback");
                    SimulateInstallFailure?.Invoke("before-candidate-rollback");
#endif
                    // Installation may already have placed the replacement at the
                    // live path. Move it back out before restoring the old data/WAL
                    // pair; mixing a new encrypted data file with the old WAL makes
                    // both otherwise-complete states unreadable.
                    if (movedSource && File.Exists(backupFilename) && File.Exists(_settings.Filename))
                    {
                        Move(_settings.Filename, tempFilename, Left(), undo: true);
                        candidateIsLive = false;
                        RebuildRecovery.Sync(_settings.Filename, syncs);
                    }
                }, rollbackErrors);

                TryRollback(() =>
                {
#if DEBUG || TESTING
                    Reachability.FaultPoint("before-source-rollback");
                    SimulateInstallFailure?.Invoke("before-source-rollback");
#endif
                    if (movedSource && File.Exists(backupFilename))
                    {
                        Move(backupFilename, _settings.Filename, Left(), undo: true);
                        sourceIsLive = true;
                        RebuildRecovery.Sync(_settings.Filename, syncs);
                    }
                }, rollbackErrors);

                TryRollback(() =>
                {
                    // The original WAL is only compatible with the original data
                    // file. Keep it at the backup path when data restoration failed.
                    if (!sourceIsLive) return;
#if DEBUG || TESTING
                    Reachability.FaultPoint("before-log-rollback");
                    SimulateInstallFailure?.Invoke("before-log-rollback");
#endif
                    if (!File.Exists(logFile) && movedLog && File.Exists(backupLogFilename))
                    {
                        Move(backupLogFilename, logFile, Left(), undo: true);
                        logIsLive = true;
                        RebuildRecovery.Sync(_settings.Filename, syncs);
                    }
                }, rollbackErrors);

                if (sourceIsLive && !logIsLive)
                {
                    TryRollback(() =>
                    {
#if DEBUG || TESTING
                        Reachability.FaultPoint("before-source-retraction");
                        SimulateInstallFailure?.Invoke("before-source-retraction");
#endif
                        // A source without its WAL can silently omit acknowledged
                        // commits. Retract it so the backup remains a coherent pair.
                        if (File.Exists(_settings.Filename) && !File.Exists(backupFilename))
                        {
                            Move(_settings.Filename, backupFilename, Left(), undo: true);
                            sourceIsLive = false;
                            RebuildRecovery.Sync(_settings.Filename, syncs);
                        }
                    }, rollbackErrors);
                }

                TryRollback(() =>
                {
                    // Prefer the completed replacement at the live path whenever
                    // restoration of the original data/WAL pair did not finish.
                    if (!sourceIsLive && File.Exists(tempFilename) && !File.Exists(_settings.Filename))
                    {
#if DEBUG || TESTING
                        Reachability.FaultPoint("before-candidate-republish");
                        SimulateInstallFailure?.Invoke("before-candidate-republish");
#endif
                        Move(tempFilename, _settings.Filename, Left(), undo: true);
                        candidateIsLive = true;
                        RebuildRecovery.Sync(_settings.Filename, syncs);
                    }
                }, rollbackErrors);

                var originalIsLive = sourceIsLive && logIsLive;

                if (originalIsLive)
                {
                    // The unpublished replacement is a full copy of the database, possibly
                    // without the encryption of the original. Do not leave it behind.
                    TryRollback(() =>
                    {
#if DEBUG || TESTING
                        Reachability.FaultPoint("before-candidate-cleanup");
                        SimulateInstallFailure?.Invoke("before-candidate-cleanup");
#endif
                        DeleteReplacement(tempFilename);
                    }, rollbackErrors);
                }

                // Rollback is bounded: it settles on the original pair, else on the
                // replacement, else it reports what it could not repair. Any of the file
                // operations above can fail, so no further compensation is attempted.
                var liveState =
                    originalIsLive ? LiveStateOriginal :
                    candidateIsLive ? LiveStateReplacement :
                    LiveStateIncomplete;

                installException.Data[LiveStateDataKey] = liveState;

                // An incomplete rollback keeps the recovery marker: neither stale source
                // data nor a missing file may be opened as a database.
                if (liveState != LiveStateIncomplete)
                    TryRollback(() => RebuildRecovery.Complete(_settings.Filename, syncs, Math.Max(MoveTimeoutSeconds, Left()),
                        finished: _settings.SharedOneFile && liveState == LiveStateReplacement), rollbackErrors);

                if (rollbackErrors.Count > 0)
                    installException.Attach(RollbackErrorsDataKey, new AggregateException(rollbackErrors));
                throw;
            }

            return difference;
        }

        /// <summary>
        /// A replacement that will not be published is a full copy of the database, possibly without
        /// the encryption of the original. While it is built its content is in its WAL as well.
        /// </summary>
        private static void DeleteReplacement(string tempFilename)
        {
            // Wait out a virus scanner or sync client inspecting the new file, as for the marker.
            FileHelper.Exec(ReplacementDeleteTimeoutSeconds, () => File.Delete(tempFilename));
            FileHelper.Exec(ReplacementDeleteTimeoutSeconds, () => File.Delete(FileHelper.GetLogFile(tempFilename)));
        }

        private static void DiscardReplacement(string tempFilename, Exception failure)
        {
            var cleanupErrors = new List<Exception>();
            TryRollback(() => DeleteReplacement(tempFilename), cleanupErrors);
            if (cleanupErrors.Count > 0)
                failure.Attach(RollbackErrorsDataKey, new AggregateException(cleanupErrors));
        }

        private static void Move(string source, string target, int timeoutSeconds, bool undo = false) => FileHelper.Exec(timeoutSeconds, () =>
        {
            Simulate(source, target);
            File.Move(source, target);
        }, undo ? DeniedTimeoutSeconds : 0);

        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        internal static void Simulate(string source, string target)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("SimulateMoveFailure");
            SimulateMoveFailure?.Invoke(source, target);
#endif
        }

        private static void TryRollback(Action rollback, ICollection<Exception> errors)
        {
            try { rollback(); }
            catch (Exception error) { errors.Add(error); }
        }

        /// <summary>
        /// Read first 16kb (2 PAGES) in bytes
        /// </summary>
        private byte[] ReadFirstBytes(bool useAesStream = true)
        {
            var buffer = new byte[PAGE_SIZE * 2];
            var factory = _settings.CreateDataFactory(useAesStream);

            using (var stream = factory.GetStream(false, true))
            {
                stream.Position = 0;
                stream.ReadFully(buffer, 0, buffer.Length);
            }

            return buffer;
        }
    }
}
