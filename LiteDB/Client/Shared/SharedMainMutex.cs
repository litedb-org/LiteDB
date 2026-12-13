using System;
using System.Diagnostics;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// A direct, bounded acquisition of the database's main named mutex outside the turnstile
    /// (mapped open validation, final close, mapped rebuild recovery). On Unix it also takes the
    /// database's <see cref="SharedLockFile"/> after the mutex and drops it before the mutex, as
    /// <see cref="SharedMutexTurnstile"/> does: another process whose named mutex lives in another
    /// store (account, runtime patch, container) holds the same flock and so still excludes this one.
    /// Where a named mutex is itself a file lock (macOS, Linux ARM64) both waits poll instead of a
    /// blocking timed WaitOne (<see cref="SharedNamedMutexWait"/>).
    /// </summary>
    internal sealed class SharedMainMutex : IDisposable
    {
        private readonly Mutex _main;
        private readonly SharedLockFile _file;

        internal SharedMainMutex(EngineSettings settings)
        {
            _main = SharedMutexFactory.Create(SharedMutexNameFactory.Create(settings.Filename, settings.SharedMutexNameStrategy));
            _file = SharedLockFile.For(settings.Filename, settings.DataStream != null || settings.LogStream != null);
        }

        /// <summary>
        /// Wait at most <paramref name="timeout"/> for both. On false neither is held; on true
        /// <paramref name="abandoned"/> reports an abandoned named mutex, as WaitOne would.
        /// </summary>
        internal bool TryEnter(TimeSpan timeout, out bool abandoned)
        {
            var waited = Stopwatch.StartNew();
            abandoned = false;
            bool held;
            try { held = SharedNamedMutexWait.WaitOne(_main, timeout); }
            catch (AbandonedMutexException) { held = true; abandoned = true; }
            if (!held || _file == null) return held;
            bool entered;
            try
            {
                var left = timeout - waited.Elapsed;
                entered = _file.Enter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            }
            catch
            {
                _main.ReleaseMutex();
                throw;
            }
            if (!entered) _main.ReleaseMutex();
            return entered;
        }

        /// <summary>
        /// As <see cref="TryEnter"/>, queued at the turnstile <paramref name="turn"/> as every operation's
        /// acquisition is (<see cref="SharedMutexTurnstile.TryWait(Mutex, TimeSpan)"/>), within one budget.
        /// </summary>
        internal bool TryEnterQueued(Mutex turn, TimeSpan timeout, out bool abandoned)
        {
            abandoned = false;
            try { return new SharedMutexTurnstile(turn, _file).TryWait(_main, timeout); }
            catch (AbandonedMutexException)
            {
                abandoned = true;
                return true;
            }
        }

        /// <summary>Release an ownership taken by <see cref="TryEnter"/> or <see cref="TryEnterQueued"/>: the lock file first.</summary>
        internal void Exit()
        {
            try { _file?.Exit(); }
            finally { _main.ReleaseMutex(); }
        }

        public void Dispose() => _main.Dispose();
    }
}
