using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Holds the shared mutex on a dedicated thread on behalf of one owner thread,
    /// so the owner's operations keep one engine without reacquiring the mutex.
    /// A Mutex can only be released by the thread that acquired it. A recursion
    /// kept on the owner's own thread would wedge every other thread and process
    /// until the owner happened to call back in; this holder can be ended by any
    /// thread. The hold ends when requested, when the owner thread exits, or at the
    /// first moment without operations or holds after the idle or total limit.
    /// Both limits grow with the cost of opening the engine, so ending a pin to let
    /// other processes in never costs the owner more than a fraction of its time.
    /// A waiter ends the pin too: another thread of the instance at the owner's next
    /// idle moment, another process (seen at the turnstile) once the pin has held for
    /// at least the cost of reopening the engine.
    /// </summary>
    internal sealed class SharedMutexPin
    {
        internal static readonly TimeSpan IdleLimit = TimeSpan.FromMilliseconds(100);
        internal static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(1);
        private const int HoldPerOpen = 10;
        // Least hold before a waiting process ends the pin, and at least the reopen cost.
        internal static readonly TimeSpan YieldAfter = TimeSpan.FromMilliseconds(10);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

#if NET8_0_OR_GREATER
        private SharedWriterTenure _tenure;
#endif
        private readonly Mutex _mutex;
        private readonly SharedMutexTurnstile _turnstile;
        private readonly Func<bool> _localWaiters;
        private readonly TimeSpan _idleLimit;
        private readonly TimeSpan _holdLimit;
        private readonly Action<SharedMutexPin, bool> _close;
        private Func<bool> _cancelled;
        // The acquiring call ended before the holder had the mutex.
        private volatile bool _givenUp;
        private readonly object _sync = new object();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _acquired = new ManualResetEventSlim(false);
        private readonly ManualResetEventSlim _released = new ManualResetEventSlim(false);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Exception _error;
        private bool _accepting = true;
        private bool _requested;
        private bool _forced;
        // Another process queued at the turnstile; probed by the holder at most every Poll.
        private bool _waiterSeen;
        private TimeSpan _lastProbe;
        private TimeSpan _yield;
        // Operations executing now, and readers or transactions spanning calls.
        private int _operations = 1;
        private int _holds;
        private object _handle;
        private volatile object _retainedCore;
        private volatile bool _coreStopped;
        internal void RetainCore(object core) => _retainedCore = core;
        /// <summary>The core of this tenure stopped after a failure, also when its holder has closed it by now.</summary>
        internal bool CoreStopped => (_retainedCore as LiteEngine)?.StorageUncertain == true || _coreStopped;
        private readonly CancellationToken _beginCancellation = TransactionBeginScope.Token;
        private readonly TimeSpan _waitTimeout = TransactionWaitBudget.Remaining(TimeSpan.FromDays(20)), _waitLimit = TransactionWaitBudget.Timeout(TimeSpan.FromDays(20));
        private TimeSpan _lastUse;
        private TimeSpan _readyAt;
        private TimeSpan _idle;
        private TimeSpan _hold;

        private SharedMutexPin(Mutex mutex, SharedMutexTurnstile turnstile, Func<bool> localWaiters,
            Action<SharedMutexPin, bool> close, TimeSpan idleLimit, TimeSpan holdLimit)
        {
            _mutex = mutex;
            _turnstile = turnstile;
            _localWaiters = localWaiters;
            _idleLimit = idleLimit;
            _holdLimit = holdLimit;
            _close = close;
            _owner = Thread.CurrentThread;
        }

        private volatile Thread _owner;
        // The thread that holds the mutex and runs the close; set before it starts.
        private Thread _holder;
        public Thread Owner => _owner;

        internal bool IsIdle { get { using (UninterruptedLock.Enter(_sync)) return _accepting && _operations == 0 && _holds == 0; } }
        /// <summary>False once the pin is ending: it accepts no new top-level operation.</summary>
        internal bool Accepting { get { using (UninterruptedLock.Enter(_sync)) return _accepting; } }

        /// <summary>The holder's probe saw another process queued at the turnstile; it probes no more.</summary>
        internal bool WaiterSeen { get { using (UninterruptedLock.Enter(_sync)) return _waiterSeen; } }

        public bool RecoveredAbandonedOwner { get; private set; }

        /// <summary>It ended without an operation or a hold: nothing was cut off, also when the owner thread is gone.</summary>
        internal bool EndedIdle { get; private set; }

        /// <summary>Set once the owner counted this pin as an engine user.</summary>
        public bool Counted { get; private set; }

        /// <summary>
        /// Called by the owner once the engine is open and counted. Idle and total
        /// limits start now and cover at least one, respectively ten, times the cost
        /// of closing and reopening the engine.
        /// </summary>
        public void MarkReady(TimeSpan cycleCost)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                this.Counted = true;
                _readyAt = _lastUse = _clock.Elapsed;
                _idle = cycleCost > _idleLimit ? cycleCost : _idleLimit;
                var hold = TimeSpan.FromTicks(cycleCost.Ticks * HoldPerOpen);
                _hold = hold > _holdLimit ? hold : _holdLimit;
                _yield = cycleCost > YieldAfter ? cycleCost : YieldAfter;
#if NET8_0_OR_GREATER
                _tenure?.Ready();
#endif
            }
        }

        /// <summary>
        /// Acquire the mutex on a new holder thread, blocking like WaitOne. The
        /// calling operation is already entered. <paramref name="close"/> runs on
        /// the holder, before release; its flag reports an abandoned or forced end.
        /// </summary>
        public static SharedMutexPin Acquire(Mutex mutex, SharedMutexTurnstile turnstile, Func<bool> localWaiters,
            Action<SharedMutexPin, bool> close, TimeSpan idleLimit, TimeSpan holdLimit, Func<bool> cancelled = null)
        {
            var pin = new SharedMutexPin(mutex, turnstile, localWaiters, close, idleLimit, holdLimit) { _cancelled = cancelled };
            var holder = new Thread(pin.Hold) { IsBackground = true, Name = "LiteDB shared mutex holder" };
            pin._holder = holder;
            SharedBackground.Start(holder);
            try { TransactionWaitBudget.Block(() => pin._acquired.Wait()); }
            catch
            {
                pin.GiveUp();
                throw;
            }
            if (pin._error != null)
            {
                holder.Join();
                ExceptionDispatchInfo.Capture(pin._error).Throw();
            }
            return pin;
        }

        // The acquiring call ends (an interrupt, a cancelled begin): the holder stops waiting for the mutex,
        // or gives it back, before the call returns.
        private void GiveUp()
        {
            _givenUp = true;
            this.Exit(hold: false);
            this.RequestRelease(force: true);
            UninterruptedLock.Wait(_released);
        }

#if NET8_0_OR_GREATER
        internal static SharedMutexPin AcquireTenure(Mutex mutex, SharedMutexTurnstile turnstile,
            Func<bool> localWaiters, Action<SharedMutexPin, bool> close, SharedWriterTenure tenure, TimeSpan idleLimit, Func<bool> cancelled = null)
        {
            var pin = new SharedMutexPin(mutex, turnstile, localWaiters, close, idleLimit, HoldLimit) { _tenure = tenure, _cancelled = cancelled };
            var holder = new Thread(pin.Hold) { IsBackground = true, Name = "LiteDB mapped writer holder" };
            pin._holder = holder;
            try { SharedBackground.Start(holder); }
            catch { tenure.Dispose(); throw; }
            try { TransactionWaitBudget.Block(() => pin._acquired.Wait()); }
            catch
            {
                pin.GiveUp();
                throw;
            }
            if (pin._error != null)
            {
                holder.Join();
                ExceptionDispatchInfo.Capture(pin._error).Throw();
            }
            return pin;
        }
#endif
        /// <summary>
        /// Enter an operation on the owner thread while the pin still holds. Once
        /// an end is due, a new top-level operation is refused so a tight loop
        /// cannot keep the holder from ever finding an idle moment. Nested
        /// operations, and operations under the owner's open holds, still enter:
        /// the pin cannot end before they complete.
        /// </summary>
        internal void BindHandle(object handle)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (_handle != null || _holds != 0 || _operations != 1)
                    throw new InvalidOperationException("The pin is already in use.");
                _handle = handle;
            }
        }

        internal void UnbindHandle(object handle)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (!ReferenceEquals(_handle, handle)) throw new InvalidOperationException("Stale handle pin.");
                _handle = null;
            }
        }

        public bool TryEnter(object handle = null)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (!ReferenceEquals(_handle, handle)) return false;
                if (_handle != null)
                {
                    if (_operations != 0) return false;
                    _owner = Thread.CurrentThread;
                }
                if (!ReferenceEquals(Thread.CurrentThread, this.Owner))
                {
#if NET8_0_OR_GREATER
                    if (_tenure == null || _operations != 0 || _holds != 0) return false;
                    _owner = Thread.CurrentThread;
#else
                    return false;
#endif
                }
                if (!_accepting) return false;
                if (_operations == 0 && _holds == 0 && this.ShouldEnd())
                {
#if NET8_0_OR_GREATER
                    // As in Exit: a tenure holder sleeps on the mapped wake word, not on _signal.
                    // Wake it while still accepting; close may detach the participant afterwards.
                    // The holder is in its pressured wait here, so this saves at most one timer tick
                    // (about 15.6 ms on Windows); no test tells the two apart.
                    _tenure?.Wake();
#endif
                    _accepting = false;
                    _signal.Set();
                    return false;
                }
                _operations++;
                return true;
            }
        }

#if NET8_0_OR_GREATER
#if DEBUG || TESTING
        /// <summary>Test injector: on the holder thread of a writer tenure, after the main mutex was
        /// released and before the tenure's participant reference is.</summary>
        internal static Action TenureReleaseStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void TenureReleasing()
        {
#if DEBUG || TESTING
            LiteDB.Utils.Reachability.FaultPoint("TenureReleaseStage");
            TenureReleaseStage?.Invoke();
#endif
        }

        /// <summary>
        /// Enter a writer tenure only while nothing runs under it and nothing holds it. Takes
        /// this pin's monitor and nothing else: it never waits for another thread or process
        /// and never nests into a running operation. A pin that is ending refuses, as for any
        /// new top-level operation. A pin without writer tenure (a reader's) always refuses.
        /// </summary>
        public bool TryEnterIdle()
        {
            using (UninterruptedLock.Enter(_sync)) return _tenure != null && _operations == 0 && _holds == 0 && this.TryEnter();
        }
#endif

        /// <summary>End an operation, or a hold when <paramref name="hold"/> is set.</summary>
        public void Exit(bool hold)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (hold) _holds--;
                else _operations--;
                _lastUse = _clock.Elapsed;
#if NET8_0_OR_GREATER
                if (_tenure != null && _operations == 0 && _holds == 0 && _tenure.ShouldEnd(boundary: true))
                {
                    _requested = true;
                    // The holder sleeps on the mapped wake word, not on _signal. Without
                    // this wake an owner that goes idle after ending its own tenure keeps
                    // main until the holder's next timed wake, while a requester waits.
                    // As in RequestRelease: never wake once close may detach the participant.
                    if (_accepting) _tenure.Wake();
                }
#endif
            }
            _signal.Set();
        }

        /// <summary>Turn the current operation into a hold that outlives the call.</summary>
        public void ToHold()
        {
            using (UninterruptedLock.Enter(_sync))
            {
                _operations--;
                _holds++;
            }
        }

        /// <summary>
        /// End the pin at its next moment without operations (and, unless forced,
        /// without holds). Forcing closes the engine under open readers and
        /// transactions, as disposing the database does.
        /// </summary>
        public void RequestRelease(bool force)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                _requested = true;
                _forced |= force;
#if NET8_0_OR_GREATER
                // Once close starts, it can detach the participant. Serialize
                // the last wake with that transition; stale release is harmless.
                if (_accepting) _tenure?.Wake();
#endif
            }
            _signal.Set();
        }

        /// <summary>
        /// True when the pin ends without waiting on the calling thread, so the
        /// caller may block until it is released.
        /// </summary>
        public bool CanWaitFrom(Thread thread)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (ReferenceEquals(thread, this.Owner) && _operations > 0) return false;
                return _forced || _holds == 0;
            }
        }

        /// <summary>
        /// True while an operation of <paramref name="thread"/> runs under this pin. The
        /// holder cannot release before it completes, even when forced.
        /// </summary>
        public bool IsOperatingOn(Thread thread)
        {
            using (UninterruptedLock.Enter(_sync)) return ReferenceEquals(thread, this.Owner) && _operations > 0;
        }

        /// <summary>True on the holder thread itself, which can never wait for its own release.</summary>
        public bool IsHolder(Thread thread) => ReferenceEquals(thread, _holder);

        /// <summary>
        /// Wait up to <paramref name="timeout"/> until the holder has closed, released the mutex and
        /// (a writer tenure) its participant reference. Unlike <see cref="WaitReleased"/> it reports
        /// nothing: the close error of a pin that ended on its own is not this caller's.
        /// </summary>
        public bool WaitEnded(TimeSpan timeout) => UninterruptedLock.Wait(_released, timeout);

        /// <summary>Wait until the holder closed the engine and released the mutex.</summary>
        public void WaitReleased()
        {
            UninterruptedLock.Wait(_released);
            if (_error != null) ExceptionDispatchInfo.Capture(_error).Throw();
        }

        [ThreadStatic] private static bool t_onHolder;
        /// <summary>True on any pin's holder thread.</summary>
        internal static bool OnHolderThread => t_onHolder;

        private void Hold()
        {
            t_onHolder = true;
            try
            {
                // A disposed connection or a caller that gave up ends the wait.
                try { _turnstile.WaitCancellable(_mutex, _waitTimeout, _beginCancellation, () => _givenUp || _cancelled?.Invoke() == true, _waitLimit); }
                catch (AbandonedMutexException) { this.RecoveredAbandonedOwner = true; }
            }
            catch (Exception ex)
            {
                _error = ex;
#if NET8_0_OR_GREATER
                try { _tenure?.Dispose(); } catch (Exception) { }
#endif
                UninterruptedLock.Set(_acquired);
                UninterruptedLock.Set(_released);
                return;
            }

            _lastUse = _clock.Elapsed;
            UninterruptedLock.Set(_acquired);
            var abandoned = true;
            Exception error = null;
            try { abandoned = this.WaitForEnd(); }
            catch (Exception ex)
            {
                error = ex;
                // A failed wake/pressure read cannot close under a live call.
                while (true)
                {
                    using (UninterruptedLock.Enter(_sync))
                    {
                        _accepting = false;
                        if (_operations == 0 || !this.Owner.IsAlive) break;
                    }
                    _signal.WaitOne(Poll);
                }
            }
            try { _close(this, abandoned); }
            catch (Exception ex) { error = error ?? ex; }
            _coreStopped = this.CoreStopped;
            _retainedCore = null;
            SharedOwnershipEvents.Release(_mutex);
            try { _turnstile.Release(_mutex); }
            catch (Exception ex) { error = error ?? ex; }
#if NET8_0_OR_GREATER
            // The tenure's participant reference can be the last one: its release then runs the final close here.
            if (_tenure != null) SharedMemoryFinalClose.Stage("tenure-releasing");
            try
            {
                try { if (_tenure != null) TenureReleasing(); }
                finally { _tenure?.Dispose(); }
            }
            catch (Exception ex) { error = error ?? ex; }
#endif
            _error = error;
            UninterruptedLock.Set(_released);
        }

        /// <summary>Returns true for an owner that exited or a forced end.</summary>
        private bool WaitForEnd()
        {
            while (true)
            {
                bool probe;
                using (UninterruptedLock.Enter(_sync))
                {
                    var ownerExited = _handle == null && !this.Owner.IsAlive;
#if NET8_0_OR_GREATER
                    if (_tenure != null && _operations == 0 && _holds == 0) ownerExited = false;
#endif
                    var drained = !_accepting && _operations == 0;
                    if (ownerExited || drained || this.ShouldEnd())
                    {
                        _accepting = false;
                        this.EndedIdle = _operations == 0 && _holds == 0;
                        return ownerExited || _forced;
                    }
                    var now = _clock.Elapsed;
                    // A tenure holder probes too. Its pressure normally arrives as a published
                    // request with a wake, but a record lapses when its renewal timer does not
                    // run (a starved thread pool, a stopped process), and is invisible until it
                    // is renewed. Every waiter for main, an attaching participant included,
                    // queues here and stays here until it owns main or dies.
                    probe = _accepting && !_waiterSeen && now - _lastProbe >= Poll;
                    if (probe) _lastProbe = now;
                }
                // Outside the lock: the owner's operations never wait for a probe.
                var waiter = probe && _turnstile.HasWaiter();
                if (waiter)
                {
                    using (UninterruptedLock.Enter(_sync))
                    {
                        _waiterSeen = true;
#if NET8_0_OR_GREATER
                        _tenure?.WaiterQueued();
#endif
                    }
                    continue;
                }
#if NET8_0_OR_GREATER
                if (_tenure != null) _tenure.Wait();
                else
#endif
                _signal.WaitOne(Poll);
            }
        }

        private bool ShouldEnd()
        {
            if (_operations > 0) return false;
            if (_forced) return true;
            if (_holds > 0) return false;
            if (_requested || !this.Counted || _localWaiters()) return true;
#if NET8_0_OR_GREATER
            if (_tenure != null)
            {
                // Also without contention: a process that is paused afterwards (a debugger, a frozen
                // container) could not answer a request, and must not keep the writer from all others.
                var idle = _clock.Elapsed - _lastUse;
                return idle >= _idle || _tenure.ShouldEnd(idle: idle);
            }
#endif
            var now = _clock.Elapsed;
            if (_waiterSeen && now - _readyAt >= _yield) return true;
            return now - _lastUse >= _idle || now - _readyAt >= _hold;
        }
    }
}
