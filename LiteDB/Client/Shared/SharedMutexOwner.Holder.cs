using System;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>The holder thread, which alone takes and releases the OS mutex.</summary>
    internal sealed partial class SharedMutexOwner
    {
        private void Run()
        {
            var idleSince = DateTime.UtcNow;
            while (true)
            {
                var signaled = _posted.Wait(Poll);
#if DEBUG || TESTING
                this.BeforeTakeCommand?.Invoke();
#endif
                Command command;
                var ownerExited = false;
                using (UninterruptedLock.Enter(_sync))
                {
                    command = _command;
                    // Publication and signal happen under this lock, so a signal without a
                    // command is stale. Reset it either way, or the next wait would return
                    // immediately and the holder would spin.
                    _posted.Reset();
#if DEBUG || TESTING
                    if (signaled && command == Command.None) Interlocked.Increment(ref EmptySignaledWakes);
#endif
                    if (command == Command.None && _held && _owner != null && !_owner.IsAlive) ownerExited = true;
                    else if (command == Command.None && !_held && DateTime.UtcNow - idleSince > HolderIdle)
                    {
                        _holder = null;
                        return;
                    }
                }

                if (command == Command.None)
                {
                    // Nobody waits for this; a caller's command is taken next round.
                    if (ownerExited)
                    {
                        try { this.ReleaseExitedOwner(); }
                        catch (Exception) { /* Retried by the next caller or poll. */ }
                    }
                    continue;
                }

                var acquired = false;
                var abandoned = false;
                var posted = false;
                Exception error = null;
                try
                {
                    switch (command)
                    {
                        case Command.Acquire: acquired = this.WaitMutex(block: true, out abandoned); break;
                        case Command.TryAcquire: acquired = this.WaitMutex(block: false, out abandoned); break;
                        case Command.Release: this.ReleaseMutex(); break;
                        case Command.ReleaseAndOpenGate:
#if DEBUG || TESTING
                            this.BeforePostedRelease?.Invoke();
#endif
                            this.ReleaseMutex();
                            break;
                        case Command.ReleaseExitedOwner: this.ReleaseExitedOwner(); break;
                    }
                }
                catch (Exception ex) { error = ex; }

                using (UninterruptedLock.Enter(_sync))
                {
                    if (command == Command.Acquire || command == Command.TryAcquire) _held = acquired;
                    idleSince = DateTime.UtcNow;
                    _acquired = acquired;
                    _abandoned = abandoned;
                    _command = Command.None;
                    if (command == Command.ReleaseAndOpenGate) posted = true;
                    else _error = error;
                }
                if (posted)
                {
                    using (UninterruptedLock.Enter(_sync)) { UninterruptedLock.Release(_gate); UninterruptedLock.Set(_released); }
                }
                else UninterruptedLock.Set(_done);
            }
        }

        private bool WaitMutex(bool block, out bool abandoned)
        {
            abandoned = false;
            try
            {
                // Queued at the turnstile within the sampled budget; slices only notice a Dispose or a caller that gave up.
                if (!block) return _turnstile.TryWait(_mutex);
                _turnstile.WaitCancellable(_mutex, _commandTimeout, CancellationToken.None, _giveUp);
                return true;
            }
            catch (AbandonedMutexException)
            {
                abandoned = true;
                return true;
            }
        }

        private void ReleaseMutex()
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (!_held) return;
                _held = false;
            }
            SharedOwnershipEvents.Release(_mutex);
            _turnstile.Release(_mutex);
        }

        /// <summary>On the holder: the owner thread exited while owning the mutex.</summary>
        private void ReleaseExitedOwner()
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (!_held || _owner == null || _owner.IsAlive) return;
                // Claim the ending ownership before cleanup. A release of it on another
                // thread (a reader disposed with its generation) then finds it ended; else
                // both would release the mutex and reopen the gate, and the second gate
                // release throws on this thread. The mutex and the gate stay held until
                // the cleanup below finishes, so nobody enters meanwhile.
                _released.Reset();
                _owner = null;
                _recursion = 0;
                _generation++;
            }
#if DEBUG || TESTING
            this.BeforeOwnerExitedCleanup?.Invoke();
#endif
            var scope = CloseReports.Defer();
            try { _ownerExited(); }
            catch (Exception) { /* The next open recovers; the mutex must still be released. */ }
            var reports = scope.Take();
            this.ReleaseMutex();
            // A caller waits for this thread: a listener must not hold it up.
            if (reports != null) ThreadPool.UnsafeQueueUserWorkItem(_ => CloseReports.Raise(reports), null);
            using (UninterruptedLock.Enter(_sync)) { UninterruptedLock.Release(_gate); UninterruptedLock.Set(_released); }
        }
    }
}
