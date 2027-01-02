using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine : ICallReports
    {
        /// <summary>How long Dispose waits for admitted calls of other threads to return.</summary>
        internal static readonly TimeSpan DisposeCallWait = TimeSpan.FromSeconds(10);

        // Calls admitted to the engine (they own the mutex and passed the disposed check)
        // that have not returned yet, per thread. Guarded by _useLock.
        private readonly Dictionary<int, int> _admitted = new Dictionary<int, int>();
        private int _admittedCalls;
        // Every connection to one database shares its native mutex, and so this name.
        private readonly string _mutexName;
        private Func<bool> _callRetains;

        /// <summary>
        /// Under _useLock, with the mutex owned: refuse a call once Dispose started, else count
        /// it. Dispose closes the engine only after every counted call of another thread
        /// returned. An engine closed under a live call can neither dispose its busy page
        /// cache (the call's pinned or writable pages leak) nor finish the call's transaction.
        /// </summary>
        private void AdmitLocked()
        {
            if (Volatile.Read(ref _disposed) != 0) throw RefusedAfterDispose();
            // Parked (Shared linger): nothing reaches the connection until an opener adopts it.
            if (_parked) throw new ObjectDisposedException(nameof(SharedEngine));
            var thread = Environment.CurrentManagedThreadId;
            _admitted.TryGetValue(thread, out var depth);
            _admitted[thread] = depth + 1;
            _admittedCalls++;
        }

        private static ObjectDisposedException RefusedAfterDispose()
        {
            Reachability.Sometimes("refusal:shared-call-after-dispose");
            return new ObjectDisposedException(nameof(SharedEngine));
        }

        private int AdmittedDepth()
        {
            using (UninterruptedLock.Enter(_useLock)) return _admitted.TryGetValue(Environment.CurrentManagedThreadId, out var depth) ? depth : 0;
        }

        // User callbacks and custom streams may open readers that escape the call.
        private bool CanScope => _settings.ReadTransform == null && _settings.DataStream == null &&
            _settings.LogStream == null && _settings.TempStream == null;

        private T QueryDatabase<T>(Func<T> Query) => this.Call(() =>
        {
            var use = OpenDatabase(scoped: this.CanScope);
            Exception failure = null;
            try
            {
                var result = Query();
                if (!_engine.HasActiveTransaction) this.ObserveHandleTimeout(_engine.HandleTimeout);
                return result;
            }
            catch (Exception error) when (error.Note(out failure)) { throw; }
            finally { this.EndCall(use, failure); }
        });

        /// <summary>
        /// End the use of an operation. When the operation threw <paramref name="failure"/>, that is what the
        /// caller gets: an error of this cleanup is attached to it (#2803).
        /// </summary>
        private void EndCall(SharedMutexPin use, Exception failure)
        {
            var first = failure;
            try { this.ReconcileTransaction(); }
            catch (Exception cleanup) { first = first.Then(SecondaryFailure.SharedRelease, cleanup); }
            try { this.CloseDatabase(use); }
            catch (Exception cleanup) { first = first.Then(SecondaryFailure.SharedRelease, cleanup); }
            if (failure == null) first.Rethrow();
        }

        /// <summary>End a use because of <paramref name="failure"/>, which the caller throws.</summary>
        private void CloseAfter(Exception failure, SharedMutexPin use, bool hold = false)
        {
            try { this.CloseDatabase(use, hold); }
            catch (Exception cleanup) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
        }

        /// <summary>Give back an ownership whose open ended with <paramref name="failure"/>, which the caller throws.</summary>
        private void GiveBack(bool turn, Exception failure)
        {
            try { if (turn) this.ExitMappedWriter(false); }
            catch (Exception cleanup) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
            try
            {
                this.EndWriterPressure();
                _owner.Exit();
            }
            catch (Exception cleanup) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
        }

        /// <summary>How a read ends its use of the database.</summary>
        private enum ReadEnd
        {
            /// <summary>Not at all: that was done, or handed over with the result.</summary>
            Kept,
            /// <summary>It opened the database for the operation.</summary>
            Close,
            /// <summary>It only owns the mutex, or a pin.</summary>
            Release,
            /// <summary>The same, and an ended transaction of this thread is forgotten.</summary>
            ReleaseAndForget
        }

        private void EndUse(SharedMutexPin use, ReadEnd end)
        {
            if (end == ReadEnd.Kept) return;
            if (end == ReadEnd.Close) { this.CloseDatabase(use); return; }
            if (end == ReadEnd.ReleaseAndForget) this.ForgetEndedTransactionThread();
            this.ReleaseSnapshotUse(use);
        }

        /// <summary>
        /// End a read that may have its own snapshot of the file: as <see cref="EndCall"/>, an error of this cleanup
        /// is attached when the read failed, also when that is only reported behind the rows in <paramref name="partial"/>.
        /// </summary>
        private void EndSnapshotRead(IBsonDataReader reader, LiteEngine snapshot, IDisposable lease, SharedMutexPin use,
            ReadEnd end, Exception failure, BufferedDataReader partial = null)
        {
            var first = failure;
            try { reader?.Dispose(); }
            catch (Exception cleanup) { first = first.Then(SecondaryFailure.SharedRelease, cleanup); }
            try { snapshot?.Dispose(); }
            catch (Exception cleanup) { first = first.Then(SecondaryFailure.SharedRelease, cleanup); }
            try { lease?.Dispose(); }
            catch (Exception cleanup) { first = first.Then(SecondaryFailure.SharedRelease, cleanup); }
            try { this.EndUse(use, end); }
            catch (Exception cleanup) { first = first.Then(SecondaryFailure.SharedRelease, cleanup); }
            if (failure == null && first != null && partial?.TakeEnd(first) != true) first.Rethrow();
        }

        private SharedCallFailure _callFailure = new SharedCallFailure();

        internal SharedCallFailure CallFailure => _callFailure;

        void ICallReports.Failed(Exception error) => _callFailure.Failed(error);

        /// <summary>
        /// Run a public call; the admission it made, if any, ends when it returns. <paramref name="recovers"/> is a call
        /// of a catch block, which often throws again: it leaves the error of the last call as it is.
        /// </summary>
        private T Call<T>(Func<T> call, bool recovers = false)
        {
            // Outside the budget: a listener's own calls have their own.
            using var reports = CloseReports.Defer();
            using var budget = new TransactionWaitBudget(SharedHandleTimeout, _mutexName);
            var readers = default(ConversionTurns);
            while (true)
            {
                this.RefuseUnusable();
                var depth = this.AdmittedDepth();
                var frame = this.OwnershipFrame(this.CallRetains);
                Exception failure = null;
                try
                {
                    var result = call();
                    if (!recovers) _callFailure.Succeeded();
                    return result;
                }
                // Only an open that would convert a 5.x file and met an open reader is repeated. It ran before
                // the operation, changed nothing, and has given back the mutex and the fence by now.
                catch (LiteException error) when (IsReaderRefusal(error))
                {
                    if (!readers.Next())
                    {
                        failure = error;
                        _callFailure.Failed(error);
                        throw;
                    }
                }
                catch (Exception error)
                {
                    failure = error;
                    _callFailure.Failed(error);
                    throw;
                }
                finally
                {
                    frame.Dispose();
                    this.EndAdmissions(depth);
                    if (depth == 0 && ReferenceEquals(Volatile.Read(ref _disposeAfterCall), Thread.CurrentThread))
                    {
                        Volatile.Write(ref _disposeAfterCall, null);
                        try { this.CompleteDeferredDispose(); }
                        catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
                    }
                }
                readers.Pause();
            }
        }

        /// <summary>Refuse a call before it reaches the connection.</summary>
        private void RefuseUnusable()
        {
            try
            {
                this.ThrowIfTeardownReentry();
                // Parked (Shared linger): no call reaches the connection, not even a read served from the participant's cache.
                if (_parked) throw new ObjectDisposedException(nameof(SharedEngine));
                if (Volatile.Read(ref _disposed) == 0) _admission?.EnsureValid();
            }
            catch (Exception error) { _callFailure.Failed(error); throw; }
        }

        private Func<bool> CallRetains => _callRetains ?? (_callRetains = this.RetainsOwnershipOnCurrentThread);

        /// <summary>
        /// Whether a call of this connection executing on the current thread keeps the native
        /// mutex: its ownership belongs to this thread, or this thread's operation is inside
        /// the pin. Either ends only after that call, and any callback it runs, returns.
        /// </summary>
        private bool RetainsOwnershipOnCurrentThread()
        {
            if (_owner.IsOwnedByCurrentThread) return true;
            var pin = _pin;
            return pin != null && pin.IsOperatingOn(Thread.CurrentThread);
        }

        // A holder thread owns the OS mutex until the close it runs has returned.
        private static readonly Func<bool> HolderRetains = () => true;

        /// <summary>
        /// Frame for work outside a public call that can run user code (a caller stream while
        /// an engine closes) under the mutex; <paramref name="retains"/> tells whether it still holds it.
        /// </summary>
        private SharedCallFrames.Scope OwnershipFrame(Func<bool> retains) =>
            SharedCallFrames.Enter(_mutexName, this, retains);

        /// <summary>
        /// A reader streaming under the ownership of <paramref name="use"/>, or else of the
        /// connection's ownership <paramref name="generation"/>, which it keeps until disposed.
        /// </summary>
        private SharedDataReader RetainingReader(IBsonDataReader reader, Action dispose, SharedMutexPin use, int generation)
        {
            Func<bool> retains = use != null
                ? () => ReferenceEquals(_pin, use)
                : (Func<bool>)(() => _owner.Generation == generation);
            return new SharedDataReader(reader, () =>
            {
                var ends = new CleanupSteps();
                ends.Run(() => { if (retains()) this.ReconcileTransaction(); });
                ends.Run(() =>
                {
                    this.AtOwnershipStage("result-reconciled");
                    dispose();
                });
                ends.ThrowFirst();
            }, _mutexName, this, retains,
                () => this.ReadRetained(reader, use, generation), _callFailure);
        }

        /// <summary>
        /// Before any blocking acquisition of the native mutex: refuse when a call or reader of
        /// another connection to this database retains the mutex on this thread, for example
        /// when its input sequence or ReadTransform callback calls this connection. The wait
        /// could never end, because that ownership is released only after the callback returns.
        /// An idle owner (a reader, pin or transaction between calls) is not in a frame and is
        /// still waited for: a pin ends for the waiter and a result may be disposed on any thread.
        /// An explicit transaction completes only on its own thread (#3073).
        /// </summary>
        private void ThrowIfCallerRetainsOwnership()
        {
            if (_handleLease != null && _pin?.IsOperatingOn(Thread.CurrentThread) == true)
                throw new InvalidOperationException("Cannot wait for this Shared handle from its executing callback.");
            if (!SharedCallFrames.RetainedByOther(_mutexName, this)) return;
            Reachability.Sometimes("refusal:shared-peer-waits-for-own-ownership");
            throw new InvalidOperationException(
                "Cannot wait for shared-mode ownership of this database from inside an operation of another " +
                "connection to it that holds the ownership on this thread, such as its input sequence or " +
                "ReadTransform callback. Use that connection for nested operations, or run them after it returns.");
        }

        private void ThrowIfTeardownReentry()
        {
            if (!SharedCallFrames.IsTearingDown(this)) return;
            if (Volatile.Read(ref _disposed) != 0)
            {
                Reachability.Sometimes("refusal:shared-teardown-reentry-after-dispose");
                throw new ObjectDisposedException(nameof(SharedEngine));
            }
            Reachability.Sometimes("refusal:shared-teardown-reentry");
            throw new InvalidOperationException("Cannot reenter a shared connection from inside its executing core teardown.");
        }

        /// <summary>Keep writer ownership until actual teardown returns, including caller-stream callbacks.</summary>
        // repair: an ordinary close that ends this connection's writer tenure repairs a fence its
        // core's opted-out commits set (Q1). Defaults to checkpoint.
        private List<Exception> CloseRetainedCore(LiteEngine core, bool checkpoint = true, bool final = false, bool? repair = null, bool? automatic = null)
        {
            using (SharedCallFrames.Enter(_mutexName, this, HolderRetains, teardown: true))
            {
                SharedOwnershipEvents.Core(this, core, SharedOwnershipEvents.Closing);
                try
                {
                    var errors = core.Close(checkpoint: checkpoint, final: final, repairOptOut: repair ?? checkpoint);
                    this.AtOwnershipStage("core-closed");
                    SharedOwnershipEvents.Core(this, core, SharedOwnershipEvents.Closed);
                    if (errors != null) this.ReportCore(core, errors, final: !(automatic ?? !final));
                    this.ExitMappedWriter(!core.StorageUncertain && (errors == null || errors.Count == 0));
                    return errors;
                }
                catch (Exception error)
                {
                    // Leave an odd mapped fence for the next protected opener. A
                    // partial close must never make its state look committed.
                    try { this.ExitMappedWriter(false); }
                    catch (Exception cleanup) { error.Attach(SecondaryFailure.SharedRelease, cleanup); }
                    throw;
                }
            }
        }

        /// <summary>
        /// Take the write turn of this process, or validate the one this connection holds. Only for a thread
        /// that owns the mutex: the next owner waits for the turn, so whoever took it first and then waited
        /// for the mutex would block every writer. True if this call took it, and has to give it back.
        /// </summary>
        private bool EnterMappedWriter()
        {
#if NET8_0_OR_GREATER
            if (!_settings.SharedOneFile) return false;
            this.AtOwnershipStage("write-turn");
            if (_mappedWriterHeld)
            {
                this.ValidateMappedWriter();
                return false;
            }
            if (!(_readers is SharedMemoryReaders mapped))
                throw new InvalidOperationException("SharedOneFile has no mapped participant.");
            mapped.Table.EnterWriter();
            _mappedWriterHeld = true;
            return true;
#else
            return false;
#endif
        }

        /// <summary>Check the write turn this connection holds, if any. Never takes one.</summary>
        private void ValidateMappedWriter()
        {
#if NET8_0_OR_GREATER
            if (_mappedWriterHeld) (_readers as SharedMemoryReaders)?.Table?.ValidateWriter();
#endif
        }

        private void ExitMappedWriter(bool publish)
        {
#if NET8_0_OR_GREATER
            if (!_mappedWriterHeld) return;
            try
            {
                // Null only after a Dispose that gave up waiting for this call (DisposeCallWait).
                (_readers as SharedMemoryReaders)?.Table?.ExitWriter(publish);
            }
            finally { _mappedWriterHeld = false; }
#endif
        }

        private void EndAdmissions(int depth)
        {
            var thread = Environment.CurrentManagedThreadId;
            using (UninterruptedLock.Enter(_useLock))
            {
                if (!_admitted.TryGetValue(thread, out var current) || current <= depth) return;
                _admittedCalls -= current - depth;
                if (depth == 0) _admitted.Remove(thread);
                else _admitted[thread] = depth;
                Monitor.PulseAll(_useLock);
            }
        }

        /// <summary>
        /// Dispose's drain: wait until no other thread's admitted call is running. Calls of the
        /// disposing thread itself (Dispose from inside an operation) are not waited for. The
        /// wait is bounded: a call blocked on something only this Dispose would end (another
        /// thread's explicit transaction holding an engine lock) must not hang it; past the
        /// bound Dispose proceeds, and that call fails on the closed engine.
        /// </summary>
        private void WaitForAdmittedCalls()
        {
            var thread = Environment.CurrentManagedThreadId;
            using (UninterruptedLock.Enter(_useLock))
            {
                UninterruptedLock.WaitUntil(_useLock, DisposeCallWait, () =>
                {
                    _admitted.TryGetValue(thread, out var own);
                    if (_admittedCalls - own <= 0) return true;
                    Reachability.Sometimes("maintenance:shared-dispose-during-active-call");
                    return false;
                });
            }
        }
    }
}
