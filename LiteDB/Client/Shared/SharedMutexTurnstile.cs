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
        public void Wait(Mutex mutex)
        {
            var queued = this.Enter();
            try
            {
#if DEBUG || TESTING
                this.BeforeMainWait?.Invoke();
#endif
                var abandoned = false;
                try { mutex.WaitOne(); }
                catch (AbandonedMutexException) { abandoned = true; }
                this.EnterFile(mutex, block: true);
                if (abandoned) throw new AbandonedMutexException();
            }
            finally
            {
                if (queued) _turn.ReleaseMutex();
            }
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
                if (!this.EnterFile(mutex, block: false)) return false;
                if (abandoned) throw new AbandonedMutexException();
                return true;
            }
            finally { _turn.ReleaseMutex(); }
        }

        /// <summary>Release an ownership taken by <see cref="Wait"/> or <see cref="TryWait"/>.</summary>
        public void Release(Mutex mutex)
        {
            try { _file?.Exit(); }
            finally { mutex.ReleaseMutex(); }
        }

        /// <summary>With the named mutex owned: take the file lock, or give the mutex back.</summary>
        private bool EnterFile(Mutex mutex, bool block)
        {
            if (_file == null) return true;
            bool entered;
            try { entered = _file.Enter(block); }
            catch
            {
                mutex.ReleaseMutex();
                throw;
            }
            if (!entered) mutex.ReleaseMutex();
            return entered;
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

        private bool Enter()
        {
            try
            {
                return _turn.WaitOne();
            }
            catch (AbandonedMutexException)
            {
                // It guards no state: a waiter that died while queued only gave up its turn.
                return true;
            }
        }
    }
}
