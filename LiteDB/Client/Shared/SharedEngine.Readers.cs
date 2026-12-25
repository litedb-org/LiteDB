using System;
using System.Runtime.ExceptionServices;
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
            using (UninterruptedLock.Enter(_localReaders))
            {
                _localReaders.TryGetValue(thread, out var count);
                _localReaders[thread] = count + 1;
            }
            return thread;
        }

        private void RemoveLocalReader(Thread owner, Engine.LiteEngine snapshot)
        {
            using (UninterruptedLock.Enter(_localReaders))
            {
                if (--_localReaders[owner] > 0) return;
                _localReaders.Remove(owner);
            }

            // Any thread may dispose the owner's last reader and so end its pin.
            var pin = _pin;
            if (!this.UsesMappedTenure && pin != null && ReferenceEquals(pin.Owner, owner))
            {
                using var waiting = pin.BeginRelease(force: false);
                if (!pin.CanWaitFrom(Thread.CurrentThread))
                {
                    this.NoteReaderCleanup("pin-left-to-holder");
                    return;
                }
                pin.WaitReleased();
                this.NoteReaderCleanup("pin-released");
            }
            this.CheckpointAfterLastReader(snapshot);
        }

        private bool HasLocalReaders(Thread thread)
        {
            using (UninterruptedLock.Enter(_localReaders)) return _localReaders.ContainsKey(thread);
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
            var use = this.TryEnterPin(pin) ? pin
                : this.CanPin() ? this.StartPin()
                : this.OpenDatabase(scoped && this.CanScope, writing: true);
            try
            {
                // Reused pins still validate the live authority before every
                // write, just like OpenDatabase's ordinary ownership path.
                this.ValidateMappedWriter();
                this.StartWriterPressure();
                var result = write();
                if (!_engine.HasActiveTransaction) this.ObserveHandleTimeout(_engine.HandleTimeout);
                return result;
            }
            finally
            {
                try { this.ReconcileTransaction(); }
                finally { this.CloseDatabase(use); }
            }
        });

        // Every use of an existing pin is a new facade admission. Taking the
        // operation first keeps close from racing this check; refusal returns it.
        private bool TryEnterPin(SharedMutexPin pin)
        {
            if (pin == null || !pin.TryEnter()) return false;
            try
            {
                using (UninterruptedLock.Enter(_useLock)) this.AdmitLocked();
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

            // A pin that ended for a waiting thread of this instance must not be replaced
            // ahead of it: let the waiters take the mutex first. This cannot deadlock. A
            // pin starts only where CanPin holds, so this thread does not own the
            // connection's mutex ownership; a pin it could not enter has stopped accepting,
            // which it does only without operations in flight, so this thread is not
            // inside one of its operations either. Nothing a waiter needs is held here.
            this.WaitForMutexWaiters();
            // From the writer request until the pin is published or given back, this thread holds
            // participant references; Dispose ends the wait and waits for it.
            using (this.EnterAcquiring()) return this.AcquireAndPublishPin();
        }

        private SharedMutexPin AcquireAndPublishPin()
        {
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
                if (_engine == null) this.OpenEngine(pin.RecoveredAbandonedOwner, writing: true);
                _databaseUsers++;
                pin.RetainCore(_engine);
                pin.MarkReady(open.Elapsed + _lastPinClose);
                using (UninterruptedLock.Enter(_useLock))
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
                using var waiting = pin.BeginRelease(force: false);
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
                using (UninterruptedLock.Enter(_useLock))
                {
                    // ReadTransform may run in a retained result after Query has
                    // returned. Its admission must drain before forced/owner-exit
                    // close, just like operations counted inside the pin itself.
                    while (_retainedReads != 0) UninterruptedLock.WaitOn(_useLock);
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
            if (abandoned) _handleLease?.Dispose();
            if (ReferenceEquals(_pin, pin)) _pin = null;
            this.NoteEndingPin(pin);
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
                    // Q1: an ordinary end of the tenure repairs a fence only its opted-out commits set.
                    // Dispose forces the end of a live owner's pin and is ordinary too, as it is for an owner
                    // that exited between its calls; one that left a transaction, a failed completion or a
                    // failed Rebuild (each forces it first) leaves the fence to protected recovery. A stopped
                    // core never repairs (LiteEngine.Close checks).
                    var repair = !abandoned || (Volatile.Read(ref _disposed) != 0 && (pin.Owner?.IsAlive == true || !_transactionRunning));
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
                        // The tenure's writer turn ends with its core, as in CloseDatabase: a request
                        // left published would make readers of every process yield, and sleep, to a
                        // writer that is gone until the advisory request expires (f-linger-nd).
                        finally
                        {
                            try { this.CloseRetainedCore(engine, checkpoint: !abandoned && !this.UsesMappedTenure, repair: repair); }
                            finally { this.EndWriterPressure(); }
                        }
                    }
                    finally
                    {
#if (DEBUG || TESTING) && NET8_0_OR_GREATER
                        SharedMemoryReaderTable.PublicationStage = previous;
#endif
                    }
                    _lastPinClose = close.Elapsed;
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
        /// Beside a <paramref name="snapshot"/> of a log of 5.x there were no such writes: the first one
        /// converts the file, which waits for the reader. Closing an engine here would do the same, for a
        /// caller that only read, and its refusal would reach that caller after the last row. Only a torn log
        /// has no page to wait for: what a writer adds beside its reader stays in the log until the final
        /// close, or the next automatic checkpoint.
        /// </summary>
        private void CheckpointAfterLastReader(Engine.LiteEngine snapshot)
        {
            if (snapshot.ReadsLegacyLog)
            {
                this.NoteReaderCleanup("legacy-log");
                return;
            }
            if (_settings.ReadOnly || !this.LogHasContent())
            {
                this.NoteReaderCleanup(_settings.ReadOnly ? "read-only" : "no-log-content");
                return;
            }
            if (!this.TryEnterForCleanup(out var abandoned, out var refusal))
            {
                this.NoteReaderCleanup("try-enter-failed");
                if (refusal != null) CloseReports.Add(_settings, new[] { refusal }, refusal, automatic: true);
                return;
            }
            if (abandoned)
            {
                this.NoteReaderCleanup("abandoned-owner");
                // Leave abandoned-owner recovery to the next ordinary open.
                _owner.Exit();
                return;
            }

            var depth = this.AdmittedDepth();
            try
            {
                using (UninterruptedLock.Enter(_useLock))
                {
                    // A disposed connection's final close does this cleanup itself.
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        this.NoteReaderCleanup("disposed");
                        return;
                    }
                    this.AdmitLocked();
                }
                if (_engine != null || _transactionRunning || _readers.OldestVersion().HasValue)
                {
                    this.NoteReaderCleanup(_engine != null ? "engine-live" : _transactionRunning ? "transaction-running" : "live-versions");
                    return;
                }
                using (this.OwnershipFrame(this.CallRetains)) this.CloseFinally(disposing: false);
                this.NoteReaderCleanup(this.LogHasContent() ? "closed-log-left" : "truncated");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                this.NoteReaderCleanup("io: " + ex.GetType().Name + ": " + ex.Message);
                // Reader disposal must not fail because the environment refused this
                // cleanup. The WAL remains authoritative and the next open recovers
                // and checkpoints it. Database errors, such as a damaged WAL, surface.
                CloseReports.Add(_settings, new[] { ex }, ex, automatic: true);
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
            if (_settings.ReadOnly || !this.LogHasContent()) return;
            if (!this.TryEnterForDispose(out var abandoned, out var refusal))
            {
                if (refusal != null) CloseReports.Add(_settings, new[] { refusal });
                return;
            }
            try
            {
                if (abandoned)
                {
                    // Another process was killed inside a call. Recovery is for the next ordinary open.
                    if (!_checkpointOff) CloseReports.Add(_settings, new[] { WriterEndedEarly() });
                    return;
                }
                if (_engine != null || _transactionRunning) return;
                using (this.OwnershipFrame(this.CallRetains)) this.CloseFinally(disposing: true);
            }
            catch (LiteException) when (_conversionWait.ReaderOpen)
            {
                // Nothing failed: the first open after the reader of this 5.x log converts the file.
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is LiteException)
            {
                // Dispose must not fail because of this cleanup, including a database the
                // open refuses (an incomplete rebuild, damage): the WAL remains authoritative
                // and the next open reports the same condition. A close checkpoint's own
                // errors are not thrown by Dispose either (#3047).
                CloseReports.Add(_settings, new[] { ex });
            }
            finally
            {
                _owner.Exit();
            }
        }

        private bool TryEnterForDispose(out bool abandoned, out Exception refusal)
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                if (this.TryEnterForCleanup(out abandoned, out refusal)) return true;
                // An open BeginTrans of this thread cannot end while it waits; that connection's close checkpoints.
                if (SharedTransactionOwnership.IsHeldByOther(_mutexName, this, Thread.CurrentThread)) return false;
                if (waited.Elapsed >= DisposeCheckpointWait || !this.LogHasContent()) return false;
                UninterruptedLock.Finish(() => Thread.Sleep(10));
            }
        }

        /// <summary>
        /// Best-effort cleanup takes the mutex like an operation, but when exclusion cannot be
        /// established (an unusable Unix lock file) it skips the checkpoint instead of failing
        /// reader or connection disposal. A failed acquisition holds neither the named mutex
        /// nor the lock file: the turnstile gives the mutex back before the error propagates. The caller
        /// reports the <paramref name="refusal"/>.
        /// </summary>
        private bool TryEnterForCleanup(out bool abandoned, out Exception refusal)
        {
            abandoned = false;
            refusal = null;
            var foundAbandoned = false;
            try
            {
                // Neither waits nor holds anything when an interrupt ends it.
                var entered = UninterruptedLock.Finish(() => _owner.TryEnter(out foundAbandoned, scoped: this.CanScope));
                abandoned = foundAbandoned;
                return entered;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is PlatformNotSupportedException)
            {
                refusal = ex;
                return false;
            }
        }

        /// <summary>Open an engine only to close it with its checkpoint. The caller owns the mutex.</summary>
        private void CloseFinally(bool disposing)
        {
            this.OpenEngine(false, final: true, writing: true);
            var engine = _engine;
            _engine = null;
            var errors = this.CloseRetainedCore(engine, final: true, automatic: !disposing);
            this.NoteFinalCloseErrors(errors);
        }

        private bool LogHasContent()
        {
            SharedCoordinationDiagnostics.Operation();
            try { return !_settings.SharedLogIsEmpty(); }
            // Not a log of this database, or not readable now: the open that needs it says why.
            catch (Exception ex) when (ex is LiteException || ex is IOException || ex is UnauthorizedAccessException) { return true; }
        }

        /// <summary>
        /// Read a small result to its end while this process owns the mutex.
        /// Returns null when it exceeds the budget; the caller then streams it
        /// from a leased snapshot of the same committed state.
        /// </summary>
        private IBsonDataReader TryBufferResult(string collection, Query query)
        {
            var values = new List<BsonValue>();
            var bytes = 0;
            using (var reader = _engine.Query(collection, query))
            {
                try
                {
                    while (reader.Read())
                    {
                        if (values.Count == BUFFERED_RESULT_VALUES) return null;
                        bytes += reader.Current.GetBytesCount(true);
                        if (bytes > BUFFERED_RESULT_BYTES) return null;
                        values.Add(reader.Current);
                    }
                }
                catch (Exception ex) when (values.Count > 0)
                {
                    // A streaming reader fails at the row that cannot be produced,
                    // after yielding the rows before it. Keep that contract.
                    return new BufferedDataReader(values, reader.Collection, ExceptionDispatchInfo.Capture(ex));
                }
                return new BufferedDataReader(values, reader.Collection);
            }
        }
    }
}
