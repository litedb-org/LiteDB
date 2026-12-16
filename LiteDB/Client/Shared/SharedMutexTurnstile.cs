using System;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// A second named mutex that every blocking acquisition of the shared mutex passes
    /// while it waits. Named mutexes are not fair: a party that just released the mutex
    /// (an ending pin that restarts, a tight loop of operations) can take it again
    /// before a waiter that was woken gets to run. A waiter holds the turnstile until it
    /// owns the mutex, so the releasing party blocks at the turnstile and the waiter goes
    /// first. The turnstile also tells a holder, in any process, that someone is waiting.
    /// Releases never touch it, so no holder of the shared mutex ever waits for it while
    /// a waiter waits for the holder. Versions without a turnstile still interoperate:
    /// they only compete for the shared mutex as before.
    /// On Unix every acquisition of the shared mutex also takes its <see cref="SharedLockFile"/>,
    /// and every release drops it first: the named mutex alone may be a different object
    /// in another process (another account, runtime patch or container).
    /// </summary>
    internal sealed class SharedMutexTurnstile
    {
        private readonly Mutex _turn;
        private readonly SharedLockFile _file;
#if DEBUG || TESTING
        internal long MainAcquisitions { get; private set; }
        internal System.Action BeforeMainWait { get; set; }
#endif

        public SharedMutexTurnstile(Mutex turn, SharedLockFile file = null)
        {
            _turn = turn;
            _file = file;
        }

        internal SharedLockFile File => _file;

        /// <summary>
        /// Block until <paramref name="mutex"/> is owned, queued at the turnstile, for at most
        /// <paramref name="timeout"/> in all when given (then a <see cref="LiteException"/> lock timeout).
        /// Throws <see cref="AbandonedMutexException"/> as <see cref="WaitHandle.WaitOne()"/> does.
        /// </summary>
        public void Wait(Mutex mutex, TimeSpan? timeout = null) => this.WaitCancellable(mutex, timeout, CancellationToken.None, null);

        // Where a named mutex is a file lock, waits poll instead of blocking (SharedNamedMutexWait).
#if DEBUG || TESTING
        /// <summary>Test hook: this turnstile's waits poll (or not), whatever the platform.</summary>
        internal bool Polls { get; set; } = SharedNamedMutexWait.PollsByDefault;
        /// <summary>Test hook: the slice of this turnstile's blocking cancellable waits.</summary>
        internal TimeSpan Slice { get; set; } = CancelPoll;
#else
        private bool Polls => SharedNamedMutexWait.PollsByDefault;
        private TimeSpan Slice => CancelPoll;
#endif

        /// <summary>
        /// As <see cref="Wait"/> without a limit, but gives up both gates and throws
        /// <see cref="ObjectDisposedException"/> once <paramref name="cancelled"/> turns true (the
        /// connection was disposed). Named mutexes cannot join a WaitAny on every platform, so the
        /// wait blocks in short slices (where named mutexes are file locks it polls instead, see
        /// <see cref="SharedNamedMutexWait"/>).
        /// Holding the turnstile meanwhile keeps every other waiter behind it, so leaving the main
        /// mutex's queue between slices loses no turn.
        /// </summary>
        public void WaitCancellable(Mutex mutex, Func<bool> cancelled) => this.WaitCancellable(mutex, null, CancellationToken.None, cancelled);

        internal void WaitCancellable(Mutex mutex, TimeSpan? timeout, CancellationToken cancellation) =>
            this.WaitCancellable(mutex, timeout, cancellation, null);

        // How often a cancellable wait looks at its cancellation where it blocks in between.
        private static readonly TimeSpan CancelPoll = TimeSpan.FromMilliseconds(20);

        /// <summary>
        /// The common wait: an optional overall <paramref name="timeout"/> (a transaction's wait budget),
        /// a begin <paramref name="cancellation"/> token and a connection-disposal <paramref name="cancelled"/>
        /// check. The lock file is taken after the mutex within what is left of the same budget.
        /// </summary>
        internal void WaitCancellable(Mutex mutex, TimeSpan? timeout, CancellationToken cancellation, Func<bool> cancelled)
        {
            var clock = Stopwatch.StartNew();
            var queued = this.Enter(timeout, cancellation, cancelled);
            try
            {
#if DEBUG || TESTING
                this.BeforeMainWait?.Invoke();
#endif
                var abandoned = false;
                try
                {
                    if (!this.WaitNative(mutex, Left(timeout, clock), cancellation, cancelled))
                        throw LiteException.LockTimeout("Shared native writer", timeout.Value);
                }
                catch (AbandonedMutexException) { abandoned = true; }
                this.EnterFile(mutex, timeout, clock, cancellation, cancelled);
#if DEBUG || TESTING
                MainAcquisitions++;
#endif
                if (abandoned) throw new AbandonedMutexException();
            }
            finally
            {
                if (queued) _turn.ReleaseMutex();
            }
        }

        /// <summary>
        /// Wait for <paramref name="mutex"/> queued at the turnstile, as <see cref="Wait"/> does,
        /// for at most <paramref name="timeout"/> in all. False when it is not owned by then.
        /// Throws <see cref="AbandonedMutexException"/> for an abandoned <paramref name="mutex"/>.
        /// </summary>
        public bool TryWait(Mutex mutex, System.TimeSpan timeout)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            bool queued;
            try { queued = SharedNamedMutexWait.WaitOne(_turn, timeout, this.Polls); }
            catch (AbandonedMutexException) { queued = true; }
            if (!queued) return false;
            try
            {
#if DEBUG || TESTING
                this.BeforeMainWait?.Invoke();
#endif
                var remaining = timeout - clock.Elapsed;
                var abandoned = false;
                try { if (!SharedNamedMutexWait.WaitOne(mutex, remaining > System.TimeSpan.Zero ? remaining : System.TimeSpan.Zero, this.Polls)) return false; }
                catch (AbandonedMutexException) { abandoned = true; }
                // The lock file shares the same budget.
                remaining = timeout - clock.Elapsed;
                if (!this.EnterFile(mutex, remaining > System.TimeSpan.Zero ? remaining : System.TimeSpan.Zero)) return false;
#if DEBUG || TESTING
                MainAcquisitions++;
#endif
                if (abandoned) throw new AbandonedMutexException();
                return true;
            }
            finally { _turn.ReleaseMutex(); }
        }

        /// <summary>Try both gates without barging ahead of an already queued waiter.</summary>
        public bool TryWait(Mutex mutex)
        {
            try { if (!_turn.WaitOne(0)) { LiteDB.SharedEngine.DiagTrace?.Invoke(_file?.Path + " trywait:turn-busy"); return false; } }
            catch (AbandonedMutexException) { }
            try
            {
                var abandoned = false;
                try { if (!mutex.WaitOne(0)) { LiteDB.SharedEngine.DiagTrace?.Invoke(_file?.Path + " trywait:main-busy"); return false; } }
                catch (AbandonedMutexException) { abandoned = true; }
                // Held in another mutex domain: the mutex is not available after all.
                if (!this.EnterFile(mutex, System.TimeSpan.Zero)) { LiteDB.SharedEngine.DiagTrace?.Invoke(_file?.Path + " trywait:file-busy"); return false; }
#if DEBUG || TESTING
                MainAcquisitions++;
#endif
                if (abandoned) throw new AbandonedMutexException();
                return true;
            }
            finally { _turn.ReleaseMutex(); }
        }

        /// <summary>Release an ownership taken by <see cref="Wait"/> or <see cref="TryWait(Mutex)"/>.</summary>
        public void Release(Mutex mutex)
        {
            try { _file?.Exit(); }
            finally { mutex.ReleaseMutex(); }
        }

        /// <summary>With the named mutex owned: take the file lock within <paramref name="timeout"/>, or give the mutex back.</summary>
        private bool EnterFile(Mutex mutex, TimeSpan timeout)
        {
            if (_file == null) return true;
            bool entered;
            try { entered = _file.Enter(timeout); }
            catch
            {
                mutex.ReleaseMutex();
                throw;
            }
            if (!entered) mutex.ReleaseMutex();
            return entered;
        }

        /// <summary>
        /// With the named mutex owned: wait for the file lock within the rest of <paramref name="timeout"/>,
        /// in slices that look at the cancellations (if any). On a timeout, failure or cancellation the
        /// mutex is given back before the error propagates.
        /// </summary>
        private void EnterFile(Mutex mutex, TimeSpan? timeout, Stopwatch clock, CancellationToken cancellation, Func<bool> cancelled)
        {
            if (_file == null) return;
            var sliced = cancelled != null || cancellation.CanBeCanceled;
            try
            {
                while (true)
                {
                    if (cancellation.CanBeCanceled) Engine.TransactionBeginScope.Check(cancellation);
                    var left = Left(timeout, clock);
                    var slice = !sliced ? left ?? Timeout.InfiniteTimeSpan : left.HasValue && left.Value < CancelPoll ? left.Value : CancelPoll;
                    if (_file.Enter(slice)) return;
                    if (left.HasValue && clock.Elapsed >= timeout.Value)
                        throw LiteException.LockTimeout("Shared native writer", timeout.Value);
                    if (cancelled != null) SharedNamedMutexWait.ThrowIfCancelled(cancelled);
                }
            }
            catch
            {
                mutex.ReleaseMutex();
                throw;
            }
        }

        /// <summary>True when another participant is queued for the shared mutex.</summary>
        public bool HasWaiter()
        {
            try
            {
                if (!_turn.WaitOne(0)) return true;
            }
            catch (AbandonedMutexException)
            {
                // A waiter died while queued; this thread now owns the turnstile.
            }
            _turn.ReleaseMutex();
            return false;
        }

        private static TimeSpan? Left(TimeSpan? timeout, Stopwatch clock)
        {
            if (!timeout.HasValue) return null;
            var left = timeout.Value - clock.Elapsed;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        /// <summary>
        /// Wait for a named mutex within <paramref name="timeout"/> (none: no limit). With a cancellation
        /// it waits in steps: the begin token is checked before each try, the disposal check after each
        /// try that did not acquire. A step is a blocking slice, or where named mutexes are file locks
        /// (<see cref="Polls"/>) a WaitOne(0) followed by the back-off pause of
        /// <see cref="SharedNamedMutexWait"/>; a limited wait without cancellation uses its timed wait.
        /// </summary>
        private bool WaitNative(Mutex mutex, TimeSpan? timeout, CancellationToken cancellation, Func<bool> cancelled)
        {
            if (!cancellation.CanBeCanceled && cancelled == null)
                return timeout.HasValue ? SharedNamedMutexWait.WaitOne(mutex, timeout.Value, this.Polls) : mutex.WaitOne();
            var clock = Stopwatch.StartNew();
            while (true)
            {
                if (cancellation.CanBeCanceled) Engine.TransactionBeginScope.Check(cancellation);
                var left = Left(timeout, clock);
                if (this.Polls)
                {
                    if (mutex.WaitOne(0)) return true;
                }
                else
                {
                    var slice = left.HasValue && left.Value < this.Slice ? left.Value : this.Slice;
#if DEBUG || TESTING
                    if (slice > TimeSpan.Zero) SharedNamedMutexWait.BlockingTimedWaits++;
#endif
                    if (mutex.WaitOne(slice)) return true;
                }
                if (left.HasValue && clock.Elapsed >= timeout.Value) return false;
                if (cancelled != null) SharedNamedMutexWait.ThrowIfCancelled(cancelled);
                if (this.Polls)
                {
                    var pause = TimeSpan.FromMilliseconds(SharedNamedMutexWait.PauseMilliseconds(clock.ElapsedMilliseconds));
                    var rest = Left(timeout, clock);
                    Thread.Sleep(rest.HasValue && rest.Value < pause ? rest.Value : pause);
                }
            }
        }

        private bool Enter(TimeSpan? timeout, CancellationToken cancellation, Func<bool> cancelled)
        {
            try
            {
                if (!this.WaitNative(_turn, timeout, cancellation, cancelled)) throw LiteException.LockTimeout("Shared turnstile", timeout.Value);
                return true;
            }
            catch (AbandonedMutexException)
            {
                // It guards no state: a waiter that died while queued only gave up its turn.
                return true;
            }
        }
    }
}
