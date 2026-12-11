using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        private volatile bool _releaseNativeAfterPin;

        private void DeferNativeRelease()
        {
            _releaseNativeAfterPin = true;
            _handles?.Dispose();
        }

        // Leased streaming readers of this instance, per creating thread.
        private readonly Dictionary<Thread, int> _localReaders = new Dictionary<Thread, int>();
        // Holder of the mutex for the thread iterating a leased reader; null when none.
        private volatile SharedMutexPin _pin;
        // Time the last pin took to close its engine; ending the next pin costs as much.
        private TimeSpan _lastPinClose;

#if DEBUG || TESTING
        internal TimeSpan PinIdleLimit { get; set; } = SharedMutexPin.IdleLimit;

        internal TimeSpan PinHoldLimit { get; set; } = SharedMutexPin.HoldLimit;

        internal SharedMutexPin Pin => _pin;
#else
        private TimeSpan PinIdleLimit => SharedMutexPin.IdleLimit;

        private TimeSpan PinHoldLimit => SharedMutexPin.HoldLimit;
#endif

        private Thread AddLocalReader()
        {
            var thread = Thread.CurrentThread;
            lock (_localReaders)
            {
                _localReaders.TryGetValue(thread, out var count);
                _localReaders[thread] = count + 1;
            }
            return thread;
        }

        private void RemoveLocalReader(Thread owner)
        {
            lock (_localReaders)
            {
                if (--_localReaders[owner] > 0) return;
                _localReaders.Remove(owner);
            }

            // Any thread may dispose the owner's last reader and so end its pin.
            var pin = _pin;
            if (!this.UsesMappedTenure && pin != null && ReferenceEquals(pin.Owner, owner))
            {
                pin.RequestRelease(force: false);
                if (!pin.CanWaitFrom(Thread.CurrentThread)) return;
                pin.WaitReleased();
            }
            this.CheckpointAfterLastReader();
        }

        private bool HasLocalReaders(Thread thread)
        {
            lock (_localReaders) return _localReaders.ContainsKey(thread);
        }

        /// <summary>
        /// Run a write while owning the mutex. A write issued by a thread that is
        /// still iterating one of this instance's leased readers pins the engine:
        /// a holder thread keeps the mutex between that thread's calls, as the
        /// pre-v13 reader did. Otherwise every such write would reopen and replay
        /// a WAL that the open reader keeps growing, which is quadratic in the loop.
        /// </summary>
        private T WriteDatabase<T>(Func<T> write, bool scoped = false) => this.Call(() =>
        {
            this.ThrowIfForeignLocalTransaction(writing: true);
            var pin = _pin;
            var probeEnter = TenureProbe.Now();
            SharedMutexPin use;
            if (this.TryEnterPin(pin)) { use = pin; TenureProbe.Time("write.enter.reused-pin", probeEnter); }
            else if (this.CanPin()) { use = this.StartPin(); TenureProbe.Time("write.enter.started-pin", probeEnter); }
            else { use = this.OpenDatabase(scoped && this.CanScope, writing: true); TenureProbe.Time("write.enter.open-database", probeEnter); }
            var probeBody = TenureProbe.Now();
            try
            {
                // Reused pins still validate the live authority before every
                // write, just like OpenDatabase's ordinary ownership path.
                if (_mappedWriterHeld) this.EnterMappedWriter();
                this.StartWriterPressure();
                return write();
            }
            finally
            {
                TenureProbe.Time("write.body", probeBody);
                var probeExit = TenureProbe.Now();
                try { this.ReconcileTransaction(); }
                finally { this.CloseDatabase(use); }
                TenureProbe.Time("write.exit", probeExit);
            }
        });

        // Every use of an existing pin is a new facade admission. Taking the
        // operation first keeps close from racing this check; refusal returns it.
        private bool TryEnterPin(SharedMutexPin pin)
        {
            if (pin == null || !pin.TryEnter()) return false;
            try
            {
                lock (_useLock) this.AdmitLocked();
                return true;
            }
            catch { this.CloseDatabase(pin); throw; }
        }

        /// <summary>
        /// A thread iterating a leased reader pins; an ending pin of its own is
        /// replaced directly. A holder cannot acquire a mutex this thread owns.
        /// </summary>
        private bool CanPin() =>
            !_transactionRunning && (this.UsesMappedTenure || this.HasLocalReaders(Thread.CurrentThread)) && !_owner.IsOwnedByCurrentThread;

        /// <summary>
        /// Acquire the mutex on a holder thread and open the engine for this thread.
        /// Returns the pin with the calling operation entered.
        /// </summary>
        private SharedMutexPin StartPin()
        {
            this.ThrowIfForeignLocalTransaction();
            this.ThrowIfCallerRetainsOwnership();
            this.RetireCoordinatedReads();
            var other = _pin;
            if (other != null) other.RequestRelease(force: false);
            var probeStart = TenureProbe.Now();

            // A pin that ended for a waiting thread of this instance must not be replaced
            // ahead of it: let the waiters take the mutex first. This cannot deadlock. A
            // pin starts only where CanPin holds, so this thread does not own the
            // connection's mutex ownership; a pin it could not enter has stopped accepting,
            // which it does only without operations in flight, so this thread is not
            // inside one of its operations either. Nothing a waiter needs is held here.
            this.WaitForMutexWaiters();
            TenureProbe.Time("pin.start.wait-local-waiters", probeStart);
            SharedMutexPin pin;
            // Counted while acquiring, so that another pin of this instance ends for us too.
            this.AddMutexWaiter();
            try
            {
                pin = this.AcquirePin();
            }
            finally
            {
                this.RemoveMutexWaiter();
            }
            try
            {
                // The holder owns the mutex on behalf of this thread.
                if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(SharedEngine));
                RejectAbandonedTransaction();
                var open = Stopwatch.StartNew();
                var probeOpen = TenureProbe.Now();
                if (_engine == null) { this.OpenEngine(pin.RecoveredAbandonedOwner, writing: true); TenureProbe.Time("pin.start.open-engine", probeOpen); }
                else TenureProbe.Hit("pin.start.engine-already-open");
                _databaseUsers++;
                pin.MarkReady(open.Elapsed + _lastPinClose);
                lock (_useLock)
                {
                    // Dispose reads the pin under this lock after marking itself disposed:
                    // it either sees this pin and ends it, or this start is refused.
                    this.AdmitLocked();
                    _pin = pin;
                }
                return pin;
            }
            catch
            {
                pin.Exit(hold: false);
                pin.RequestRelease(force: false);
                pin.WaitReleased();
                throw;
            }
        }

        /// <summary>
        /// Runs on the pin's holder thread while it still owns the mutex. An
        /// abandoned or forced end closes the engine even under the owner's open
        /// readers and transactions; nothing else can use it after the release.
        /// </summary>
        private void ClosePin(SharedMutexPin pin, bool abandoned)
        {
            using (this.OwnershipFrame(HolderRetains))
            try
            {
                this.AtOwnershipStage("before-tenure-close");
                lock (_useLock)
                {
                    // ReadTransform may run in a retained result after Query has
                    // returned. Its admission must drain before forced/owner-exit
                    // close, just like operations counted inside the pin itself.
                    while (_retainedReads != 0) Monitor.Wait(_useLock);
                    this.ClosePinEngine(pin, abandoned);
                }
            }
            finally
            {
                if (Volatile.Read(ref _disposed) != 0 && _releaseNativeAfterPin)
                {
                    try { _readers.Dispose(); }
                    finally
                    {
                        try { this.DisposeCoordination(); }
                        finally { _admission?.Dispose(); }
                    }
                }
            }
        }

        private void ClosePinEngine(SharedMutexPin pin, bool abandoned)
        {
            if (ReferenceEquals(_pin, pin)) _pin = null;
            if (!pin.Counted) return;

            try
            {
                if (abandoned) _databaseUsers = 0;
                else _databaseUsers--;

                if (_databaseUsers == 0 && (abandoned || !_transactionRunning) && _engine != null)
                {
                    var engine = _engine;
                    _engine = null;
                    var close = Stopwatch.StartNew();
                    var probeClose = TenureProbe.Now();
#if (DEBUG || TESTING) && NET8_0_OR_GREATER
                    var previous = SharedMemoryReaderTable.PublicationStage;
                    SharedMemoryReaderTable.PublicationStage = HandoffPublication;
#endif
                    try
                    {
                        try { this.AtOwnershipStage("tenure-handoff"); }
                        // Mapped handoff leaves committed WAL authoritative. Close storage
                        // and publish its fence before WRITE/main release; final-reference
                        // cleanup retains the separately protected checkpoint.
                        finally { this.CloseRetainedCore(engine, checkpoint: !abandoned && !this.UsesMappedTenure); }
                    }
                    finally
                    {
#if (DEBUG || TESTING) && NET8_0_OR_GREATER
                        SharedMemoryReaderTable.PublicationStage = previous;
#endif
                    }
                    _lastPinClose = close.Elapsed;
                    TenureProbe.Time("pin.close.core+exit-writer", probeClose);
                }
            }
            finally
            {
                if (abandoned)
                {
                    // A forced end of a live owner's pin is terminal in either
                    // Shared mode. Only a dead legacy owner retains its diagnostic
                    // marker; its foreign-facade refusal lease still ends here.
                    if (_localTransactions != null || _transactionThread?.IsAlive != false)
                        this.EndTransaction(releaseHold: false);
                    else this.ReleaseTransactionLease();
                }
            }
        }

        /// <summary>
        /// Writes made while readers were leased leave a WAL that only a full
        /// checkpoint can remove. Once the last reader anywhere is gone, close an
        /// engine here so the data file alone is again the whole database, as it
        /// was after the pre-v13 reader closed its engine. Best effort: it never
        /// waits for another owner of the mutex, whose own close checkpoints.
        /// </summary>
        private void CheckpointAfterLastReader()
        {
            if (_settings.ReadOnly || !LogHasContent(_settings.Filename)) return;
            if (!_owner.TryEnter(out var abandoned, scoped: this.CanScope)) return;
            if (abandoned)
            {
                // Leave abandoned-owner recovery to the next ordinary open.
                _owner.Exit();
                return;
            }

            var depth = this.AdmittedDepth();
            try
            {
                lock (_useLock)
                {
                    // A disposed connection's final close does this cleanup itself.
                    if (Volatile.Read(ref _disposed) != 0) return;
                    this.AdmitLocked();
                }
                if (_engine != null || _transactionRunning || _readers.OldestVersion().HasValue) return;
                using (this.OwnershipFrame(this.CallRetains)) this.CloseFinally();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Reader disposal must not fail because the environment refused this
                // cleanup. The WAL remains authoritative and the next open recovers
                // and checkpoints it. Database errors, such as a damaged WAL, surface.
            }
            finally
            {
                this.EndAdmissions(depth);
                _owner.Exit();
            }
        }

        /// <summary>How long a final close waits for another connection's use of the mutex.</summary>
        internal static readonly TimeSpan DisposeCheckpointWait = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The connection's final close: checkpoint what its operations left below the
        /// close threshold. The current owner of the mutex may be a read-only connection,
        /// which never checkpoints, so wait for it instead of leaving the WAL to it. The
        /// wait is bounded: this thread may itself keep that owner busy (another
        /// connection's operation on the same thread). A WAL another close removed ends it.
        /// </summary>
        private void CheckpointOnDispose()
        {
            // Mapped final checkpoint belongs to the last table reference under
            // exclusive DMS. A facade's cleanup must not reopen and bless a core
            // whose holder just failed its close and left an uncertain fence.
            if (_settings.SharedOneFile) return;
            if (_settings.ReadOnly || !LogHasContent(_settings.Filename)) return;
            if (!this.TryEnterForDispose(out var abandoned)) return;
            try
            {
                if (abandoned || _engine != null || _transactionRunning) return;
                using (this.OwnershipFrame(this.CallRetains)) this.CloseFinally();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is LiteException)
            {
                // Dispose must not fail because of this cleanup, including a database the
                // open refuses (an incomplete rebuild, damage): the WAL remains authoritative
                // and the next open reports the same condition. A close checkpoint's own
                // errors were never raised by Dispose either.
            }
            finally
            {
                _owner.Exit();
            }
        }

        private bool TryEnterForDispose(out bool abandoned)
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                if (_owner.TryEnter(out abandoned, scoped: this.CanScope)) return true;
                if (waited.Elapsed >= DisposeCheckpointWait || !LogHasContent(_settings.Filename)) return false;
                Thread.Sleep(10);
            }
        }

        /// <summary>Open an engine only to close it with its checkpoint. The caller owns the mutex.</summary>
        private void CloseFinally()
        {
            this.OpenEngine(false, final: true, writing: true);
            var engine = _engine;
            _engine = null;
            this.CloseRetainedCore(engine, final: true);
        }

        private static bool LogHasContent(string filename)
        {
            SharedCoordinationDiagnostics.Operation();
            var log = new FileInfo(FileHelper.GetLogFile(filename));
            return log.Exists && log.Length > 0;
        }
    }
}
