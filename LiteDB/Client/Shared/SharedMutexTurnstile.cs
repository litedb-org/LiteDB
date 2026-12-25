using System;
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
        /// Block until <paramref name="mutex"/> is owned, queued at the turnstile.
        /// Throws <see cref="AbandonedMutexException"/> as <see cref="WaitHandle.WaitOne()"/> does.
        /// </summary>
        public void Wait(Mutex mutex) => this.WaitCancellable(mutex, null);

        // How often a cancellable wait looks at its cancellation where it blocks in between.
        private static readonly TimeSpan CancelPoll = TimeSpan.FromMilliseconds(20);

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
        /// As <see cref="Wait(Mutex)"/>, but gives up both gates and throws
        /// <see cref="ObjectDisposedException"/> once <paramref name="cancelled"/> turns true (the
        /// connection was disposed). Named mutexes cannot join a WaitAny on every platform, so the
        /// wait blocks in short slices (where named mutexes are file locks it polls instead, see
        /// <see cref="SharedNamedMutexWait"/>).
        /// Holding the turnstile meanwhile keeps every other waiter behind it, so leaving the main
        /// mutex's queue between slices loses no turn.
        /// </summary>
        public void WaitCancellable(Mutex mutex, Func<bool> cancelled)
        {
            var queued = this.Enter(cancelled);
            try
            {
#if DEBUG || TESTING
                this.BeforeMainWait?.Invoke();
#endif
                var abandoned = false;
                try
                {
                    if (cancelled == null) mutex.WaitOne();
                    else SharedNamedMutexWait.WaitOrCancel(mutex, cancelled, this.Polls, this.Slice);
                }
                catch (AbandonedMutexException) { abandoned = true; }
                this.EnterFile(mutex, cancelled);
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
            try { if (!_turn.WaitOne(0)) return false; }
            catch (AbandonedMutexException) { }
            try
            {
                var abandoned = false;
                try { if (!mutex.WaitOne(0)) return false; }
                catch (AbandonedMutexException) { abandoned = true; }
                // Held in another mutex domain: the mutex is not available after all.
                if (!this.EnterFile(mutex, System.TimeSpan.Zero)) return false;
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
        /// With the named mutex owned: block for the file lock, in slices that look at
        /// <paramref name="cancelled"/> (if any), giving the mutex back on failure or cancellation.
        /// </summary>
        private void EnterFile(Mutex mutex, Func<bool> cancelled)
        {
            if (cancelled == null)
            {
                this.EnterFile(mutex, Timeout.InfiniteTimeSpan);
                return;
            }
            while (true)
            {
                if (_file == null) return;
                bool entered;
                try { entered = _file.Enter(CancelPoll); }
                catch
                {
                    mutex.ReleaseMutex();
                    throw;
                }
                if (entered) return;
                try { SharedNamedMutexWait.ThrowIfCancelled(cancelled); }
                catch
                {
                    mutex.ReleaseMutex();
                    throw;
                }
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

        private bool Enter(Func<bool> cancelled)
        {
            try
            {
                if (cancelled == null) return _turn.WaitOne();
                SharedNamedMutexWait.WaitOrCancel(_turn, cancelled, this.Polls, this.Slice);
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
