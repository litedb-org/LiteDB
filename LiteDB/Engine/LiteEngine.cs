using LiteDB.Utils;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// A public class that take care of all engine data structure access - it´s basic implementation of a NoSql database
    /// Its isolated from complete solution - works on low level only (no linq, no poco... just BSON objects)
    /// [ThreadSafe]
    /// </summary>
    public partial class LiteEngine : ILiteEngine
    {
        #region Services instances

        private LockService _locker;

        private DiskService _disk;

        private WalIndexService _walIndex;

        private HeaderPage _header;

        private TransactionMonitor _monitor;

        private SortDisk _sortDisk;

        private EngineState _state;

        // The caller's settings, or the engine's own copy once it opened read-only on its own.
        private EngineSettings _settings;

        private DirectProcessHost _host;
        // The host holds this facade's ReadTransform only weakly; the facade roots it.
        private readonly Func<string, BsonValue, BsonValue> _directReadTransform;
        private DirectFacadeLifetime _lifetime;
        private NativeAdmission _sharedAdmission;

        /// <summary>
        /// All system read-only collections for get metadata database information
        /// </summary>
        private Lazy<Dictionary<string, SystemCollection>> _systemCollections;

        /// <summary>
        /// Sequence cache for collections last ID (for int/long numbers only)
        /// </summary>
        private ConcurrentDictionary<string, long> _sequences;

        #endregion

        #region Ctor

        /// <summary>
        /// Initialize LiteEngine using connection memory database
        /// </summary>
        public LiteEngine()
            : this(new EngineSettings { DataStream = new MemoryStream() })
        {
        }

        /// <summary>
        /// Initialize LiteEngine using connection string using key=value; parser
        /// </summary>
        public LiteEngine(string filename)
            : this (new EngineSettings { Filename = filename })
        {
        }

        /// <summary>
        /// Initialize LiteEngine using initial engine settings
        /// </summary>
        public LiteEngine(EngineSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            _settings = settings;
            // Every file database opens through this process's host, also without native admission (D-23).
            if (!settings.BypassDirectHost && !settings.SharedMode && NativeAdmission.IsFile(settings))
            {
                try
                {
                    _directReadTransform = settings.ReadTransform;
                    _host = DirectProcessHost.Attach(settings.Clone());
                    _settings = _host.Settings;
                    try
                    {
                        this.CopyHostServices();
                        _lifetime = new DirectFacadeLifetime(_host, _monitor);
                    }
                    catch
                    {
                        _host.Release(_monitor);
                        _host = null;
                        throw;
                    }
                }
                catch (IOException error) when (settings.ReadOnly &&
                    (error is FileNotFoundException || error is DirectoryNotFoundException))
                {
                    throw new LiteException(LiteException.FILE_NOT_FOUND, error,
                        "File '{0}' does not exist and cannot be created in read-only mode.", settings.Filename);
                }
            }
            if (_host == null)
            {
                _sharedAdmission = settings.SharedAdmission?.Retain();
                this.OpenWithReadOnlyFallback(settings);
            }
        }

        private void OpenWithReadOnlyFallback(EngineSettings settings)
        {
            // A caller's stream that cannot be written is never repaired, migrated or checkpointed.
            if (!settings.ReadOnly && !settings.ReadOnlyStorage &&
                (settings.DataStream?.CanWrite == false || settings.LogStream?.CanWrite == false))
            {
                _settings = settings.Clone();
                _settings.ReadOnlyStorage = true;
            }

            try
            {
                this.Open();
            }
            catch (ReadOnlyOpenRequiredException)
            {
                // Keep retry flags on an engine-owned copy, including explicit ReadOnlyStorage settings.
                if (ReferenceEquals(_settings, settings)) _settings = settings.Clone();
                _settings.ReadOnly = true;
                _settings.LegacyIndexScan = true;
                this.Open();
            }
            catch (Exception ex) when (this.CanOpenWithoutRebuild(ex))
            {
                _computedRebuildPostponed = true;
                this.Open();
                // Only its checkpoint may have failed; then the log had the rebuild.
                if (this.ComputedIndexesOutdated) this.PostponeComputedRebuild(ex);
            }
        }

        #endregion

        #region Open & Close

        // Refusals that need no storage: the engine checks them again where they are used.
        private static void ValidateOpenSettings(EngineSettings settings)
        {
            if (!Enum.IsDefined(typeof(CompactStorageMode), settings.CompactStorage))
                throw new ArgumentOutOfRangeException(nameof(settings.CompactStorage));
            settings.GetCacheSize();
            if (settings.TransactionPageLimit <= 0) throw new ArgumentOutOfRangeException("transactionPageLimit");
        }

        internal bool Open()
        {
            LOG($"start initializing{(_settings.ReadOnly ? " (readonly)" : "")}", "ENGINE");

            _systemCollections = new Lazy<Dictionary<string, SystemCollection>>(this.CreateSystemCollections);
            _sequences = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard

            try
            {
                // initialize engine state 
                _state = new EngineState(this, _settings);
                this.ForgetEarlierClose();
#if NETSTANDARD2_0
                SpanAssemblies.Load();
#endif

                // Settings-only refusals precede every storage access, so a fenced
                // Shared open refused here leaves storage provably untouched.
                ValidateOpenSettings(_settings);

                // A failed rebuild may have left stale data or no canonical file.
                // Check before upgrade, recovery, or DiskService can create a new file.
                RebuildRecovery.EnsureAvailable(_settings);
                _admittedFile = null;
                this.RequireAdmittedFile();

                // before initilize, try if must be upgrade
                if (_settings.Upgrade) this.TryUpgrade();

                // initialize disk service (will create database if needed)
                _admittedFile = _sharedAdmission?.FileKey;
                _disk = _state.Disk = this.OpenDisk();

                // read page with no cache ref (has a own PageBuffer) - do not Release() support.
                // An existing file's header was just read and validated by the disk service.
                _header = _disk.TakeOpeningHeader() ?? new HeaderPage(_disk.ReadFull(FileOrigin.Data).First());
                var buffer = _header.Buffer;

                // if first byte are 1 this datafile are encrypted but has do defined password to open
                HeaderPage.EnsureNotEncrypted(buffer);

                // read header database page
                _disk.FileVersion = _header.FileVersion;

                // if database is set to invalid state, need rebuild
                this.InvalidDatafileState = buffer[HeaderPage.P_INVALID_DATAFILE_STATE] != 0;
                // A rebuild replaces files: a caller's stream is opened as it is.
                if (buffer[HeaderPage.P_INVALID_DATAFILE_STATE] != 0 && _settings.AutoRebuild && _settings.DataStream == null)
                {
                    // Announce replacement before checking the external leases: a
                    // later admission must not pass a scan that permitted rebuilding.
                    using var structural = new StructuralScope(_settings.CoordinationSignals);
                    if (_settings.AutoRebuildAllowed?.Invoke() ?? true)
                    {
                        WalIndexService.RefuseForeignLegacyLog(_disk, _header);
                        _disk.RefuseContinuedWal();
                        // The rebuild keeps the log as a backup.
                        _disk.NarrowLogRights();

                        // dispose disk access to rebuild process
                        _disk.Dispose();
                        _disk = null;

                        // rebuild database, create -backup file and include _rebuild_errors collection
                        this.Recovery(_header.Pragmas.Collation);

                        // re-initialize disk service
                        _admittedFile = _sharedAdmission?.FileKey;
                        _disk = _state.Disk = new DiskService(_settings, _state, MEMORY_SEGMENT_SIZES);

                        // read buffer header page again
                        _header = _disk.TakeOpeningHeader() ?? new HeaderPage(_disk.ReadFull(FileOrigin.Data).First());
                        buffer = _header.Buffer;

                        // if first byte are 1 this datafile are encrypted but has do defined password to open
                        HeaderPage.EnsureNotEncrypted(buffer);

                        // read header database page
                        _disk.FileVersion = _header.FileVersion;
                    }
                }

                this.ValidateCollationStamp();

                // test for same collation
                this.EnsureSameCollation(_header.Pragmas.Collation.ToString());

                _settings.OpenValidated?.Invoke();

                // initialize locker service
                // WAL recovery can replace the header; waits must use its current pragmas.
                _locker = new LockService(() => _header.Pragmas.Timeout, _settings.WaitBudgetKey);

                // initialize wal-index service
                _walIndex = new WalIndexService(_disk, _locker, _settings.SharedReaderVersions, () => _header,
                    _settings.CheckpointBackoff, _settings.CoordinationSignals);

                this.ReadsLegacyLog = !_disk.ChecksumsEnabled && !_settings.SharedLogIsEmpty();

                // if exists log file, restore wal index references (can update full _header instance)
                if (_disk.GetFileLength(FileOrigin.Log) > 0 || _disk.ChecksumsEnabled)
                {
                    _walIndex.RestoreIndex(ref _header, this.ValidateCollationStamp);
                }
                _disk.NarrowLogRights();

                this.ValidateCollationStamp();

                // initialize sort temp disk
                _sortDisk = new SortDisk(_settings.CreateTempFactory(), CONTAINER_SORT_SIZE, _header.Pragmas);

                // initialize transaction monitor as last service
                _monitor = new TransactionMonitor(_header, _locker, _disk, _walIndex, _settings.TransactionPageLimit, _settings.TransactionOwner);

                if (_settings.SharedMode) _sortDisk.Progress = this.ShowProgress;
                this.MigrateIndexOrdering();
                // The migration is saved, but a failed checkpoint after it stopped the engine: the open says so.
                _state.ThrowIfStopped();
                _sortDisk.Progress = null;
                _disk.TrimTrailingPages();

                LOG("initialization completed", "ENGINE");

                return true;
            }
            catch (Exception ex)
            {
                failure = NestingGuard.Capture(ex);

                if (!(ex is ReadOnlyOpenRequiredException)) LOG(ex.Message, "ERROR");

                this.Close(ex);
            }

            failure.Throw();
            return false;
        }

        /// <summary>
        /// Normal close process:
        /// - Stop any new transaction
        /// - Stop operation loops over database (throw in SafePoint)
        /// - Wait for writer queue
        /// - Close disks
        /// - Clean variables
        /// Without <paramref name="checkpoint"/> nothing is written: a shared connection
        /// discards an engine whose view may predate another process' commits (#3005).
        /// A shared operation's close checkpoints only a WAL past its threshold; the
        /// connection's <paramref name="final"/> close always does (#3004).
        /// </summary>
        /// <summary>The opened header marks the data file invalid (a rebuild is due).</summary>
        internal bool InvalidDatafileState { get; private set; }

        /// <summary>Opened on a file with a log that 5.x wrote: it stays so while this read-only engine has a reader.</summary>
        internal bool ReadsLegacyLog { get; private set; }

        internal bool HasActiveTransaction => _monitor != null && _monitor.HasActiveTransaction(_monitor.Owner);

        // repairOptOut: an ordinary close that ends a Shared mapped writer tenure. A publication
        // fence set only by this core's opted-out commits is repaired before the close checkpoint
        // (Q1). Abandoned, failed and unvalidated closes never pass it.
        internal List<Exception> Close(bool checkpoint = true, bool final = false, bool repairOptOut = false)
        {
            // A close already running on another thread (the close after a failure) may still delete
            // the WAL by its path: return only once it finished, so a later opener cannot lose a commit.
            return _state.RunClose(() => this.CloseOwned(checkpoint, final, repairOptOut), waitForRunning: true);
        }

        private List<Exception> CloseOwned(bool checkpoint, bool final, bool repairOptOut)
        {
            var tc = new TryCatch();
            _closeCheckpointFailure = null;
            // A failure that is still on its way to stop the engine found this close first.
            var stop = this.StopCause;
            _stopErrors = stop == null ? null : new List<Exception> { stop };

            // stop running all transactions
            tc.Catch(() => _monitor?.Dispose());

            // No transaction runs any more: sync the opted-out commits and publish them, so the
            // close checkpoint and the next opener find an ordinary, repaired fence (Q1).
            var repairFailed = false;
            if (repairOptOut && !_settings.ReadOnly && !_state.Stopped && _state.WriteFailure == null && _header != null)
            {
                var before = tc.Exceptions.Count;
                tc.Catch(() => _walIndex?.RepairOptedOutPublication());
                // A failed sync is never retried by the checkpoint: the fence stays for recovery.
                repairFailed = tc.Exceptions.Count != before;
            }

            // After a failure (its stop in progress, or recorded) nothing may be written, and no sync
            // retried on the handle that failed.
            if (checkpoint && !repairFailed && !_settings.ReadOnly && !_state.Stopped && _state.WriteFailure == null &&
                _header != null && (_disk.CommitsEndWithEngine || (this.CheckpointPages > 0 && (final || this.CloseCheckpointDue()))) && !this.AdmittedFileReplaced)
            {
                // Backfill safe pages; reclaim only when all readers have drained.
                var before = tc.Exceptions.Count;
                tc.Catch(() => _walIndex?.TryCloseCheckpoint());
                if (tc.Exceptions.Count != before) _closeCheckpointFailure = tc.Exceptions[before];
            }

            this.NoteLateStop(tc.Exceptions);
            this.NoteLogBeforeClose();
            // close all disk streams (and delete log if empty)
            tc.Catch(() => _disk?.Dispose());

            // delete sort temp file
            tc.Catch(() => _sortDisk?.Dispose());

            // dispose lockers
            tc.Catch(() => _locker?.Dispose());

            _sharedAdmission?.Dispose();
            return tc.Exceptions;
        }

        /// <summary>WAL size (in pages) that triggers a checkpoint; 0 disables automatic checkpoints.</summary>
        // Storage that cannot be written is never checkpointed: writes require a caller-supplied log.
        // Neither is a read-only engine (its read transactions complete through CommitAndReleaseTransaction).
        private int CheckpointPages => _settings.ReadOnlyStorage || _settings.ReadOnly ? 0 : _settings.CheckpointEachCommit ? 1 : _header.Pragmas.Checkpoint;

        /// <summary>
        /// Every close checkpoints unless a shared connection set a threshold: its short-lived
        /// engines leave a smaller WAL to the next operation, whose replay costs less than the
        /// checkpoint's syncs. The WAL stays authoritative, so crash recovery is unchanged.
        /// </summary>
        private bool CloseCheckpointDue()
        {
            var threshold = _settings.CloseCheckpointPages;
            if (threshold <= 0) return true;
            var pages = Math.Min(threshold, this.CheckpointPages);
            return _disk.GetFileLength(FileOrigin.Log) >= (long)pages * PAGE_SIZE;
        }

        /// <summary>
        /// Exception close database:
        /// - Stop diskQueue
        /// - Stop any disk read/write (dispose)
        /// - Dispose sort disk
        /// - Dispose locker
        /// - Checks Exception type for INVALID_DATAFILE_STATE to auto rebuild on open
        /// </summary>
        internal List<Exception> Close(Exception ex, EngineState origin = null)
        {
            var state = _state; // once: a rebuild may open the engine again meanwhile
            if (origin != null && !ReferenceEquals(origin, state)) return new List<Exception>();

            // Never waits for a close in progress: that close's checkpoint may wait for locks the
            // failing caller still holds. The disposing caller waits for this one instead.
            // Without a state the open failed at its first step: the caller must see that error, not one of this close.
            return state == null ? this.CloseOwned(ex) : state.RunClose(() => this.CloseOwned(ex), waitForRunning: false);
        }

        #endregion

#if DEBUG || TESTING
        // exposes for unit tests
        internal Action<long, FileOrigin> BeforePageRead { set => _state.BeforePageRead = value; }
        internal WalIndexService GetWalIndex() => _walIndex;
        internal Action<string> CheckpointStage { set => _state.CheckpointStage = value; }
        internal TransactionMonitor GetMonitor() => _monitor;
        internal Action<PageBuffer> SimulateDiskReadFail { set => _state.SimulateDiskReadFail = value; }
        internal Action<PageBuffer> SimulateDiskWriteFail { set => _state.SimulateDiskWriteFail = value; }
        internal Action<PageBuffer> SimulateDataWriteFail { set => _state.SimulateDataWriteFail = value; }
        internal bool SimulateDeferredCheckpointStop { set => _state.DeferCheckpointStop = value; }
        internal Action SimulateAfterFailedWalWrite { set => _state.AfterFailedWalWrite = value; }
        internal Action<string> SimulateCrashPoint { set => _state.AtCrashPoint = value; }
        internal Action SimulateBeforeTransactionAdmission { set => _locker.BeforeTransactionAdmission = value; }
        internal Action SimulateBeforeExclusiveAdmission { set => _locker.BeforeExclusiveAdmission = value; }
        internal Action SimulateAfterExclusiveAdmission { set => _locker.AfterExclusiveAdmission = value; }
        internal Action SimulateBeforeEmptyLogDelete { set => _state.BeforeEmptyLogDelete = value; }
        internal Action SimulateWaitingForClose { set => _state.WaitingForClose = value; }
#endif

        /// <summary>
        /// Run checkpoint command to copy log file into data file
        /// </summary>
        public int Checkpoint()
        {
            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            // A fatal failure tears down the shared monitor; surface its cause before accessing it.
            _state.Validate();
            if (_host != null)
            {
                this.EnsureWriteAllowed();
                return _host.Maintain(() => _host.Engine.Checkpoint(), _lifetime);
            }
            // Fail before a checkpoint journals the header into a caller's log it cannot finish.
            if (_settings.ReadOnlyStorage && !_settings.ReadOnly && _disk.GetFileLength(FileOrigin.Log) > 0)
                throw new NotSupportedException("A stream of this database cannot be written, so its log cannot be checkpointed.");
            if (_settings.ReadOnlyStorage) return 0;
            this.RequireAdmittedFile();
            try { return _settings.ReadOnly ? 0 : _walIndex.Checkpoint(); }
            catch (Exception ex)
            {
                _state.Handle(ex);
                if (_state.ClosedUnderCall(ex)) throw LiteException.CallCutOff(ex);
                _state.ThrowIfInterrupted(ex);
                throw;
            }
        }

        internal bool StorageUncertain => _state.Stopped || _state.WriteFailure != null;
        /// <summary>See <see cref="WalIndexService.DataFileComplete"/>.</summary>
        internal bool DataFileComplete => _walIndex?.DataFileComplete ?? false;

        /// <summary>The failure that stopped this engine, or null while it runs.</summary>
        internal Exception StopFailure => _state.Failure;
        internal void SyncSharedRecovery() => _disk.SyncSharedRecovery();

        /// <summary>A failure or damage has stopped this engine.</summary>
        internal bool IsStopped => _state.Stopped;

        /// <summary>Whether a transaction or a write operation of this thread is in progress. False once the engine has closed.</summary>
        internal bool HasThreadTransaction => !_state.Disposed && !_state.Stopped && _monitor.GetTransaction(false, false, out _) != null;

        internal int ReadVersion => _walIndex.CurrentReadVersion;

        public void Dispose()
        {
            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            this.RefuseDisposeInsideHandleCall();
            // One disposer drains this facade: concurrent ones rolled back one idle handle twice.
            bool disposed;
            using (CloseReports.Defer())
            {
                disposed = _disposeElection.Run(() => this.Dispose(true), this.LeavesDispose);
                if (!disposed && !_state.LeavesClose()) _host?.WaitForNestedClose();
            }
            if (disposed) GC.SuppressFinalize(this);
        }

        private readonly DisposeElection _disposeElection = new DisposeElection();

        protected virtual void Dispose(bool disposing)
        {
            System.Threading.Interlocked.Exchange(ref _disposing, 1); // before the monitor is read: see CopyHostServices
            // First: a handle call can wait for a thread that waits behind the Rebuild.
            if (disposing) _host?.BeginDispose(_lifetime);
            if (disposing) _monitor?.DrainHandleCalls();
            if (_host == null) this.ReportDispose(this.Close());
            else _lifetime?.Dispose();
        }
    }
}
