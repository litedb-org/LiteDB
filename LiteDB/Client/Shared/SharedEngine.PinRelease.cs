using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB
{
    /// <summary>
    /// Dispose returns only after the pins of this connection have finished releasing.
    /// A pin's holder thread closes the engine, releases the main mutex and, for a writer
    /// tenure, drops its participant reference afterwards. When that reference is the
    /// participant's last, the final close (checkpoint, retirement, native admission and lock
    /// release) runs on the holder thread. Without this wait the last Dispose could return
    /// while that close was still to come, and an in-process Direct open, a copy or a delete
    /// of the file right after Dispose failed intermittently.
    /// </summary>
    public partial class SharedEngine
    {
        // Pins whose holder started closing (ClosePinEngine ran) and may still be releasing:
        // a tenure that ended on its own, for a waiter or on its limits. Guarded by _useLock.
        private readonly List<SharedMutexPin> _endingPins = new List<SharedMutexPin>();
        // The live pin a Dispose from inside one of this connection's own calls had to leave
        // to its holder; the outermost call waits for it when it returns.
        private SharedMutexPin _deferredPin;
        // Held until then, so that the holder leaves its close reports to that thread.
        private IDisposable _deferredWait;
        // Threads of this connection acquiring the writer mutex (and depth), with participant
        // references (a tenure, a writer request) held meanwhile. Dispose ends their wait and waits
        // for them to give those references back. Guarded by _useLock.
        private readonly Dictionary<Thread, int> _acquiring = new Dictionary<Thread, int>();

        /// <summary>Count the calling thread as acquiring until the returned scope is disposed.</summary>
        private AcquiringScope EnterAcquiring()
        {
            var thread = Thread.CurrentThread;
            using (UninterruptedLock.Enter(_useLock))
            {
                _acquiring.TryGetValue(thread, out var depth);
                _acquiring[thread] = depth + 1;
            }
            return new AcquiringScope(this, thread);
        }

        private void ExitAcquiring(Thread thread)
        {
            // Also on an interrupted thread: Dispose waits for the count to go down.
            using (UninterruptedLock.Enter(_useLock))
            {
                if (_acquiring[thread] > 1) _acquiring[thread]--;
                else _acquiring.Remove(thread);
                Monitor.PulseAll(_useLock);
            }
        }

        private readonly struct AcquiringScope : IDisposable
        {
            private readonly SharedEngine _engine;
            private readonly Thread _thread;
            internal AcquiringScope(SharedEngine engine, Thread thread) { _engine = engine; _thread = thread; }
            public void Dispose() => _engine?.ExitAcquiring(_thread);
        }

        private bool OthersAcquiring(Thread current) =>
            _acquiring.Count > (_acquiring.ContainsKey(current) ? 1 : 0);

#if DEBUG || TESTING
        internal int EndingPinCount { get { using (UninterruptedLock.Enter(_useLock)) return _endingPins.Count; } }
#endif

        /// <summary>Under _useLock, on the holder thread, as the pin starts to close.</summary>
        private void NoteEndingPin(SharedMutexPin pin)
        {
            _endingPins.RemoveAll(ended => ended.WaitEnded(TimeSpan.Zero));
            _endingPins.Add(pin);
        }

        /// <summary>
        /// Wait, bounded by <see cref="DisposeCallWait"/>, until every pin of this connection that
        /// started closing has released, and the pin left by a deferred Dispose too. What remains
        /// of such a release is local to this process: the rest of the pin's engine close, the
        /// mutex release and dropping one participant reference, plus the final close when that
        /// reference is the last. None of it takes a lock a caller can hold: the holder needs
        /// _useLock, which no caller holds here, and the table's private gate; the final close
        /// takes the main and bootstrap mutexes only when no connection of this process is left,
        /// so no caller of this process can hold them. Past the bound Dispose returns anyway; the
        /// holder finishes the close when it can, and until then the participant stays attached.
        /// The holder thread itself is skipped: it can never wait for its own release.
        /// </summary>
        private void AwaitPinsReleased(SharedMutexPin deferred = null, TimeSpan spent = default)
        {
            var pins = new List<SharedMutexPin>();
            if (deferred != null) pins.Add(deferred);
            // spent: what a refused park of this release already waited; the bound is one for both.
            var clock = Stopwatch.StartNew();
            TimeSpan Waited() => clock.Elapsed + spent;
            var current = Thread.CurrentThread;
            bool overdue;
            using (UninterruptedLock.Enter(_useLock))
            {
                // Acquisitions of other threads see the disposal within a poll and give their
                // references back; a pin they already got closes like any other and is noted.
                overdue = !UninterruptedLock.WaitUntil(_useLock, DisposeCallWait - Waited(), () => !this.OthersAcquiring(current));
                pins.AddRange(_endingPins);
                _endingPins.Clear();
            }
            if (overdue)
            {
                this.ReportCloseOverdue(Waited());
                return;
            }
            foreach (var pin in pins)
            {
                if (pin.IsHolder(current)) continue;
                var remaining = DisposeCallWait - Waited();
                if (pin.WaitEnded(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)) continue;
                this.ReportCloseOverdue(Waited());
                return;
            }
        }

        /// <summary>
        /// Runs on the pin's holder thread while it still owns the mutex. An
        /// abandoned or forced end closes the engine even under the owner's open
        /// readers and transactions; nothing else can use it after the release.
        /// </summary>
        private void ClosePin(SharedMutexPin pin, bool abandoned)
        {
            var ends = new CleanupSteps();
            using (this.OwnershipFrame(HolderRetains))
            {
                ends.Run(() =>
                {
                    this.AtOwnershipStage("before-tenure-close");
                    using (UninterruptedLock.Enter(_useLock))
                    {
                        // ReadTransform may run in a retained result after Query has
                        // returned. Its admission must drain before forced/owner-exit
                        // close, just like operations counted inside the pin itself.
                        while (_retainedReads.Count != 0) UninterruptedLock.WaitOn(_useLock);
                        this.ClosePinEngine(pin, abandoned);
                    }
                });
                if (Volatile.Read(ref _disposed) != 0 && _releaseNativeAfterPin)
                {
                    ends.Run(_readers.Dispose);
                    ends.Run(this.DisposeCoordination);
                    ends.Run(() => _admission?.Dispose());
                }
            }
            ends.ThrowFirst();
        }

        private void ReportCloseOverdue(TimeSpan waited)
        {
            Reachability.Sometimes("maintenance:shared-dispose-pin-release-bound");
            SharedDiagnostics.CloseOverdue(_settings.Filename, waited);
        }

        /// <summary>
        /// The deferred part of a Dispose made from inside one of this connection's calls, run
        /// when the outermost call returns. With a live pin its holder closes the engine and
        /// the native resources itself; otherwise this thread does, as Dispose would have.
        /// </summary>
        private void CompleteDeferredDispose()
        {
            try
            {
                var pin = Interlocked.Exchange(ref _deferredPin, null);
                if (pin != null)
                {
                    this.AtOwnershipStage("dispose-waits-for-pin");
                    using (_deferredWait) this.AwaitPinsReleased(pin);
                    return;
                }
                this.AwaitPinsReleased();
                this.WaitForAdmittedCalls();
                this.DisposeOwnedResources();
            }
            finally { UninterruptedLock.Set(_disposeDone); }
        }

        // Set once the first Dispose (or the outermost call it was deferred to) has closed.
        private readonly ManualResetEventSlim _disposeDone = new ManualResetEventSlim(false);
        private volatile Thread _disposingThread;

        /// <summary>
        /// A Dispose after the first, on another thread, waits (within DisposeCallWait) until the
        /// first has closed the connection. Not where the first may be waiting for this very
        /// thread: on the first disposer's own thread (a nested Dispose), inside one of the
        /// connection's calls (the close is deferred to the outermost call, which that wait would
        /// block), on a pin's holder thread, on a thread still acquiring the writer for this
        /// connection (the first waits for it to give its references back, e.g. from a caller
        /// stream while the pin's core opens), and inside one of the connection's core teardowns
        /// (it holds the lock the first needs, e.g. a result's close checkpoint).
        /// </summary>
        private void AwaitDisposeCompletion()
        {
            if (_disposeDone.IsSet || ReferenceEquals(_disposingThread, Thread.CurrentThread) ||
                SharedMutexPin.OnHolderThread || SharedCallFrames.IsTearingDown(this) ||
                this.AdmittedDepth() != 0) return;
            using (UninterruptedLock.Enter(_useLock)) if (_acquiring.ContainsKey(Thread.CurrentThread)) return;
            UninterruptedLock.Wait(_disposeDone, DisposeCallWait);
        }
    }
}
