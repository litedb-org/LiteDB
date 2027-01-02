using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Vector;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine : ILiteEngine
    {
        // An operation's engine closes without checkpoint until the WAL reaches this many
        // pages: replaying up to 400 KiB at the next open costs less than the checkpoint's syncs.
        internal const int CLOSE_CHECKPOINT_PAGES = 50;

        private readonly EngineSettings _settings;
        private readonly NativeAdmission _admission;
        private readonly Mutex _mutex;
        private readonly SharedMutexTurnstile _turnstile;
        private readonly SharedMutexOwner _owner;
        // Guards the engine's user count, which a reader disposed on another thread also updates.
        private readonly object _useLock = new object();
        private readonly ISharedReaderRegistry _readers;
        private readonly SharedFileHandles _handles;
        private LiteEngine _engine;
        private WalRecoveryReport _recoveryReport;
        private volatile bool _transactionRunning = false;
        private Thread _transactionThread;
        private int _databaseUsers;
        private SharedMutexPin _transactionUse;
        private SharedLocalTransactionOwner _localTransactions;
        private SharedLocalTransactionOwner.Lease _localTransaction;
        private SharedTransactionOwnership.Lease _transactionLease;
        // ABI-2 mapped WRITE tenure is held while this connection's writable core
        // exists.  The local named mutex still orders facades; the mapped byte orders
        // processes and provides a kernel-visible dead-man switch.
        private bool _mappedWriterHeld;
        // Read-only snapshots streaming under the mutex (no lease could be registered).
        private readonly HashSet<LiteEngine> _mutexSnapshots = new HashSet<LiteEngine>();
        private int _disposed;

        public SharedEngine(EngineSettings settings)
        {
            SharedMutexFactory.EnsureSupported();
            if (settings.CheckpointSyncs == 1) throw EngineSettings.SharedCheckpointSyncsRefused();
            _settings = settings.Clone();
            _settings.TransactionOwner = new TransactionOwnerToken();
            _settings.SharedMode = true;
            NativeAdmission.NormalizeShared(_settings);
            _readOnlyLegacyFallback = ValidateOneFileSettings(_settings);
            // Bind reopens, mutex and snapshot registry to one construction-time path.
            NativeAdmission.NormalizeSharedNamespace(_settings);
            _settings.SharedDurability = new SharedDurabilityState();
            _readers = _settings.SharedOneFile ? null : CreateReaderRegistry(_settings);
            // A rebuild would replace the files under live snapshot readers. Scan the
            // registry only when an open is about to rebuild, not on every operation.
            _settings.AutoRebuildAllowed = () => !_readers.OldestVersion().HasValue;
            // Each operation opens and closes an engine. Share one back-off so a
            // long-lived reader cannot make every close pay for partial checkpoint.
            _settings.CheckpointBackoff = new CheckpointBackoff();
            _settings.CloseCheckpointPages = CLOSE_CHECKPOINT_PAGES;
            // Opening the files is most of an operation's fixed cost. Keep the handles,
            // never the engine state: every operation still reads the files afresh.
            if (_settings.Filename != ":memory:" && _settings.Filename != ":temp:" &&
                _settings.DataStream == null && _settings.LogStream == null &&
                SharedFileHandles.IsSupportedFor(_settings.Filename))
                _settings.SharedFileHandles = _handles = new SharedFileHandles();

            var name = _mutexName = _settings.WaitBudgetKey = SharedMutexNameFactory.Create(_settings.Filename, _settings.SharedMutexNameStrategy);

            try
            {
                _mutex = SharedMutexFactory.Create(name);
                _turnstile = new SharedMutexTurnstile(SharedMutexFactory.Create(name + ".Turn"), SharedLockFile.For(_settings.Filename, _settings.DataStream != null || _settings.LogStream != null));
            }
            catch (NotSupportedException ex)
            {
                if (ex is PlatformNotSupportedException)
                {
                    throw;
                }

                throw new PlatformNotSupportedException("Shared mode is not supported in platforms that do not implement named mutex.", ex);
            }
            _owner = new SharedMutexOwner(_mutex, _turnstile, this.OnOwnerExited, this.IsDisposed);
            try
            {
#if NET8_0_OR_GREATER
                // Legacy family: wait for a local idle mapped close before admission, holding nothing.
                if (!_settings.SharedOneFile) SharedParticipantRegistry.ReleaseIdleBeforeExclusive(_settings);
#endif
                // Another connection of this process reads that way already: join it, and do not try to attach.
                var protectedReads = this.MayReadProtected && (NativeAdmission.HasProtectedReaders(_settings.Filename) || this.WouldLockOutWriters());
                if (!protectedReads && NativeAdmission.IsFile(_settings))
                {
                    try { _settings.SharedAdmission = _admission = this.OpenAdmission(); }
                    catch (Exception error) when (this.CanFallBackToLegacyReadOnlyAdmission(error))
                    {
                        // Darwin: the admission lock file cannot be created (w1-08-01 on macOS).
                        _settings.SharedOneFile = false;
                        _readOnlyLegacyFallback = true;
                        _settings.SharedAdmission = _admission = NativeAdmission.OpenShared(_settings, readOnlyFallback: true);
                    }
                }
                try { if (!protectedReads) _readers = _readers ?? CreateReaderRegistry(_settings); }
                catch (Exception error) when (this.MayReadProtected && _admission != null && DatabaseLockFile.IsPermissionFailure(error))
                {
                    _admission.Dispose();
                    _settings.SharedAdmission = _admission = null;
                    protectedReads = true;
                }
                if (protectedReads)
                {
                    _settings.SharedOneFile = false;
                    _readOnlyLegacyFallback = true;
                    _settings.SharedAdmission = _admission = NativeAdmission.OpenShared(_settings, protectedReads: true);
                    _readers = new SharedProtectedReaders();
                }
                _settings.SharedReaderVersions = _readers.LiveVersions;
                BindParticipantSettings(_settings, _readers);
                // Shared linger parking: the settings this connection was constructed with.
                _constructedValues = _settings.ConnectionValues();
#if NET8_0_OR_GREATER
                if (_readers is SharedMemoryReaders mapped)
                {
                    _readCache = mapped.Table.ReadCache;
                    _localTransactions = mapped.Table.LocalTransactions;
                    Interlocked.Exchange(ref _handleTimeoutTicks, mapped.Table.HandleTimeout.Ticks);
                }
#endif
            }
            catch (Exception error)
            {
                foreach (var part in new IDisposable[] { _readers, _admission, _handles, _mutex })
                {
                    try { part?.Dispose(); }
                    catch (Exception cleanup) { error.Attach(SecondaryFailure.SharedRelease, cleanup); }
                }
                throw;
            }
        }

        /// <summary>
        /// Returns the operation's pin, or null for recursive mutex ownership.
        /// Open for an operation. A <paramref name="scoped"/> caller closes on the same thread
        /// before it returns; its ownership then takes the OS mutex directly on this thread.
        /// </summary>
        private SharedMutexPin OpenDatabase(bool scoped = false, bool writing = false)
        {
            if (writing || _localTransactions != null) this.ThrowIfForeignLocalTransaction(writing);
            // Writers retire idle read handles before _useLock, preserving lock order.
            if (writing) this.RetireCoordinatedReads();
            var pin = _pin;
            if (pin != null)
            {
                if (this.TryEnterPin(pin))
                {
                    try
                    {
                        if (writing) this.ValidateMappedWriter();
                        else if (!_transactionRunning) _engine.RequireAdmittedFile(); // a write is checked at its commit
                    }
                    catch (Exception error) { this.CloseAfter(error, pin); throw; }
                    return pin;
                }
                // Another thread needs the mutex: end the pin at its next idle moment.
                if (!ReferenceEquals(pin.Owner, Thread.CurrentThread)) pin.RequestRelease(force: false);
            }

            if (this.UsesMappedTenure && !_owner.IsOwnedByCurrentThread && !_transactionRunning) return this.StartPin();
            this.RefuseBesideStoppedRead(pin);

            // A write uses this connection's participant from here until it is admitted. Dispose, which
            // detaches the participant, waits for it as for a starting pin.
            using var acquiring = writing ? this.EnterAcquiring() : default;
            // Acquire mutex for every call to open DB.
            var recoveredAbandonedOwner = this.EnterOwner(scoped && this.CanScope, writing);
            // A nested write uses the turn of the call around it, which goes on when this one is refused.
            var tookTurn = false;

            try
            {
                // A Dispose that did not see this write above may have detached the participant already.
                if (writing && Volatile.Read(ref _disposed) != 0) throw RefusedAfterDispose();
                RejectAbandonedTransaction();
                if (writing) tookTurn = this.EnterMappedWriter();
                this.AtOwnershipStage("before-admission");
            }
            catch (Exception error) { this.GiveBack(tookTurn, error); throw; }

            // Check, open and count under one lock. A reader disposed on another thread
            // closes the engine in CloseDatabase once the count reaches zero; between a
            // separate check and increment it could close the engine this call relies on.
            using (UninterruptedLock.Enter(_useLock))
            {
                try { this.AdmitLocked(); }
                catch (Exception error) { this.GiveBack(tookTurn, error); throw; }
                // Don't create a new engine while a transaction is running.
                if (!_transactionRunning && _engine == null)
                {
                    ExceptionDispatchInfo failure = null; // thrown after the catch block, see NestingGuard
                    try
                    {
                        this.OpenEngine(recoveredAbandonedOwner, writing: writing);
                    }
                    catch (Exception error)
                    {
                        failure = ExceptionDispatchInfo.Capture(error);
                        this.GiveBack(tookTurn, error);
                    }

                    failure?.Throw();
                }
#if DEBUG || TESTING
                this.BeforeCountingUser?.Invoke();
#endif
                _databaseUsers++;
            }
            return null;
        }

        private LiteEngine CreateEngine(bool recoveredAbandonedOwner, EngineSettings settings = null)
        {
            if (_settings.SharedOneFile) _admission?.EnsureValid();
            else _admission?.FollowFile(_settings);
            const int retries = 100;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
#if DEBUG || TESTING
                    if (SimulateOpenEngine != null) return SimulateOpenEngine();
#endif
                    return new LiteEngine(settings ?? this.RetainedCoreSettings());
                }
                catch (IOException ex) when (recoveredAbandonedOwner && IsWindowsLockViolation(ex) && attempt < retries)
                {
                    // On Windows an abandoned mutex can become available just before
                    // the dead process' file handles finish closing. Keep ownership
                    // while the transient sharing violation clears.
                    Thread.Sleep(20);
                }
            }
        }

        private static bool IsWindowsLockViolation(IOException exception)
        {
            const int ERROR_SHARING_VIOLATION = 32;
            const int ERROR_LOCK_VIOLATION = 33;
            var errorCode = exception.HResult & 0xFFFF;
            return errorCode == ERROR_SHARING_VIOLATION || errorCode == ERROR_LOCK_VIOLATION;
        }

        /// <summary>
        /// Dequeue stack and dispose database on empty stack. A pinned use ends an
        /// operation, or with <paramref name="hold"/> a reader or transaction.
        /// </summary>
        private void CloseDatabase(SharedMutexPin use = null, bool hold = false, int generation = -1, bool waitForStopped = true)
        {
            if (use != null)
            {
                this.CaptureHandoffPublication();
                // A stopped core cannot linger or publish from a later idle close.
                var stopping = _engine?.StorageUncertain == true;
                var stopped = stopping || use.CoreStopped;
                if (stopped) use.RequestRelease(force: true);
                // This write is done, and an idle tenure is no reason for the readers of the cache to make room.
                if (!hold && this.UsesMappedTenure) this.EndWriterPressure();
                // The pin keeps the engine; its holder closes it.
                use.Exit(hold);
                // The holder itself, in a callback of its close, cannot wait for its own end.
                if (stopped && waitForStopped && !use.IsHolder(Thread.CurrentThread) && this.CanWaitFor(use) &&
                    // The end of a result, or of a transaction, does not wait long for a close that already runs, nor
                    // does it report again what a call has reported.
                    (!hold || !use.Reported && (stopping || use.WaitEnded(DisposeCallWait)))) use.WaitReleased();
                return;
            }

            Exception failure = null;
            try
            {
                using (UninterruptedLock.Enter(_useLock))
                {
                    // A reader of an ownership that already ended (Dispose, exited
                    // owner) was counted by that ownership, which reset the count.
                    if (generation >= 0 && generation != _owner.Generation) return;
                    if (_databaseUsers > 0 && --_databaseUsers == 0 && !_transactionRunning && _engine != null)
                    {
                        var engine = _engine;
                        _engine = null;
                        try { this.CloseRetainedCore(engine); } finally { this.EndWriterPressure(); }
                    }
                }
            }
            catch (Exception error) when (error.Note(out failure)) { throw; }
            finally
            {
                try
                {
                    this.ForgetEndedTransactionThread();
                    // Every OpenDatabase call acquires a recursion, even when it borrows.
                    // Any thread may end it, for example when disposing a reader.
                    _owner.Exit(generation);
                }
                catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
            }
        }

        /// <summary>
        /// Runs on the mutex holder thread when the owner thread exited while owning
        /// the mutex. The mutex was never released meanwhile, but the owner's open
        /// reader or transaction can no longer complete: drop the engine without
        /// writing. An exited transaction owner is reported to the next caller.
        /// </summary>
        private void OnOwnerExited()
        {
            // The mutex stays owned until this cleanup returns; its closes reach caller streams.
            using (this.OwnershipFrame(HolderRetains))
            using (UninterruptedLock.Enter(_useLock))
            {
                _databaseUsers = 0;
                var engine = _engine;
                _engine = null;
                try
                {
                    if (engine != null) this.CloseRetainedCore(engine, checkpoint: false);
                    this.CloseMutexSnapshotsLocked();
                }
                // The mapped participant owns an explicit local lease that must be
                // terminated when its pin holder dies. Legacy Shared keeps the
                // transaction marker until the next opener reports the abandoned
                // owner, preserving the pre-mapped Shared contract.
                finally
                {
                    if (_localTransactions != null) this.EndTransaction(releaseHold: false);
                    else this.ReleaseTransactionLease();
                }
            }
            _handles?.CloseIdle();
        }

        #region Read Operation
        public BsonValue Pragma(string name)
        {
            return QueryDatabase(() => _engine.Pragma(name));
        }

        public bool Pragma(string name, BsonValue value)
        {
            return WriteDatabase(() => _engine.Pragma(name, value), scoped: true);
        }

        #endregion

        #region Write Operations

        public int Checkpoint() => WriteDatabase(() => _engine.Checkpoint(), scoped: true);

        public int Insert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        {
            return WriteDatabase(() => _engine.Insert(collection, docs, autoId), scoped: docs is BsonDocument[]);
        }

        public int Update(string collection, IEnumerable<BsonDocument> docs)
        {
            return WriteDatabase(() => _engine.Update(collection, docs), scoped: docs is BsonDocument[]);
        }

        public int UpdateMany(string collection, BsonExpression extend, BsonExpression predicate)
        {
            return WriteDatabase(() => _engine.UpdateMany(collection, extend, predicate), scoped: true);
        }

        public int Upsert(string collection, IEnumerable<BsonDocument> docs, BsonAutoId autoId)
        {
            return WriteDatabase(() => _engine.Upsert(collection, docs, autoId), scoped: docs is BsonDocument[]);
        }

        public int Delete(string collection, IEnumerable<BsonValue> ids)
        {
            return WriteDatabase(() => _engine.Delete(collection, ids), scoped: ids is BsonValue[]);
        }

        public int DeleteMany(string collection, BsonExpression predicate)
        {
            return WriteDatabase(() => _engine.DeleteMany(collection, predicate), scoped: true);
        }

        public bool DropCollection(string name)
        {
            return WriteDatabase(() => _engine.DropCollection(name), scoped: true);
        }

        public bool RenameCollection(string name, string newName)
        {
            return WriteDatabase(() => _engine.RenameCollection(name, newName), scoped: true);
        }

        public bool DropIndex(string collection, string name)
        {
            return WriteDatabase(() => _engine.DropIndex(collection, name), scoped: true);
        }

        public bool EnsureIndex(string collection, string name, BsonExpression expression, bool unique)
        {
            return WriteDatabase(() => _engine.EnsureIndex(collection, name, expression, unique), scoped: true);
        }

        public bool EnsureVectorIndex(string collection, string name, BsonExpression expression, VectorIndexOptions options)
        {
            return WriteDatabase(() => _engine.EnsureVectorIndex(collection, name, expression, options), scoped: true);
        }

        #endregion

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        ~SharedEngine()
        {
            Dispose(false);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposing)
            {
                // Never block the finalizer on a holder or storage close. The pin's
                // close callbacks are weak: a pin (even idle, after the last handle
                // completed or a plain write) still owns the core and mapped WRITE.
                // Only this facade's cleanup releases them before main.
                if (_handleLease != null || _pin != null)
                    ThreadPool.QueueUserWorkItem(_ => { try { this.Dispose(true); } catch { } });
                return;
            }
            // Dispose inside a call of another database waits by this one's rules. Its reports go out after _disposeDone.
            using var reports = CloseReports.Defer();
            using var own = TransactionWaitBudget.Of(_mutexName);
            // A later Dispose returns only once the first has closed the connection.
            if (Volatile.Read(ref _disposed) != 0) { this.AwaitDisposeCompletion(); return; }
            this.ThrowIfTeardownReentry();
            // Still a live connection: the step uses the tenure this connection holds.
            this.IdleCheckpoint();
            this.DisposeAfterIdleStep();
        }

        // Dispose once the idle step ran (or was not due); a lease that could not park continues here.
        private void DisposeAfterIdleStep()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) { this.AwaitDisposeCompletion(); return; }
            _disposingThread = Thread.CurrentThread;
            var deferred = false;
            // Whatever ends this Dispose, a later one stops waiting, unless the outermost call closes and signals.
            try { deferred = this.DisposeFirst(); }
            finally { if (!deferred) UninterruptedLock.Set(_disposeDone); }
        }

        /// <summary>The first Dispose. Returns true when the close was deferred to the outermost call.</summary>
        private bool DisposeFirst()
        {
            this.RetireCoordinatedReads();
            // Any thread can end a pin. Read under the lock that orders a starting pin's publication with this Dispose.
            SharedMutexPin pin;
            using (UninterruptedLock.Enter(_useLock)) pin = _pin;
            this.MarkDisposeOverlaps(pin);
            this.CaptureHandoffPublication();
            if (pin != null)
            {
                using var waiting = pin.BeginRelease(force: true);
                if (!pin.CanWaitFrom(Thread.CurrentThread) || this.AdmittedDepth() != 0)
                {
                    // The pin's holder still closes its engine; its streams close when the outermost call returns.
                    this.DeferNativeRelease();
                    _deferredWait = pin.BeginRelease(force: true);
                    Volatile.Write(ref _deferredPin, pin);
                    Volatile.Write(ref _disposeAfterCall, Thread.CurrentThread);
                    return true;
                }
                this.AtOwnershipStage("dispose-waits-for-pin");
                try { pin.WaitReleased(); }
                catch (Exception error) { this.DisposeAfter(error); throw; }
            }

            if (this.AdmittedDepth() != 0)
            {
                // Dispose from an ordinary operation or retained Read cannot close
                // the core under its own callback. The outer call drains it.
                Volatile.Write(ref _disposeAfterCall, Thread.CurrentThread);
                return true;
            }
            // A pin that ended on its own may still be releasing on its holder thread.
            this.AwaitPinsReleased(spent: _parkWaited);
            // Calls admitted before Dispose started finish first; later ones are refused.
            this.WaitForAdmittedCalls();
            this.DisposeOwnedResources();
            return false;
        }
    }
}
