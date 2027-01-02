using System;
using System.Threading;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Native ownership for a call whose entire lifetime stays on the calling thread.
    /// A nested connection uses the holder: recursively entering the same native mutex
    /// through a second connection would otherwise admit two independent engines.
    /// </summary>
    internal sealed class SharedMutexScope
    {
        [ThreadStatic] private static int _onThread;
        private readonly Mutex _mutex;
        private readonly SharedMutexTurnstile _turnstile;

        // Guarded by SharedMutexOwner's synchronization lock.
        internal Thread Owner;
        internal static bool CanEnter => _onThread == 0;

        // Blocking acquisitions give up once this turns true (the connection was disposed).
        internal readonly Func<bool> Cancelled;

        internal SharedMutexScope(Mutex mutex, SharedMutexTurnstile turnstile, Func<bool> cancelled = null)
        {
            _mutex = mutex;
            _turnstile = turnstile;
            Cancelled = cancelled;
        }

        internal bool Take(bool block, out bool abandoned)
        {
            abandoned = false;
            try
            {
                if (block) Engine.TransactionWaitBudget.Block(() => _turnstile.WaitCancellable(_mutex, Engine.TransactionWaitBudget.Remaining(TimeSpan.FromDays(20)), CancellationToken.None, Cancelled,
                    Engine.TransactionWaitBudget.Timeout(TimeSpan.FromDays(20))));
                else if (!_turnstile.TryWait(_mutex)) return false;
            }
            catch (AbandonedMutexException) { abandoned = true; }
            _onThread++;
            return true;
        }

        internal void Release()
        {
            try { SharedOwnershipEvents.Release(_mutex); }
            finally
            {
                try { _turnstile.Release(_mutex); }
                finally { _onThread--; }
            }
        }
    }
}
