#if NET8_0_OR_GREATER
using System;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Called under main/WRITE. Bootstrap is nonblocking: an attaching process
    // may already own it while waiting for main. Keep partial checkpoint behavior
    // on contention and leave the WAL incarnation intact.
    // Order: main -> bootstrap (one try) -> DMS (one try). Only an opener waits for
    // bootstrap; a main holder that never waits for it cannot close a cycle.
    internal sealed class SharedMemoryTruncate : IDisposable
    {
        private readonly SharedMemoryAuthority _authority;
        private readonly Mutex _bootstrap;
        private bool _held, _converted;

        private SharedMemoryTruncate(SharedMemoryAuthority authority, string filename)
        {
            _authority = authority;
            _bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(
                SharedMemoryAuthority.PathFor(filename)) + ".Bootstrap");
        }

        internal static IDisposable TryEnter(SharedMemoryAuthority authority, string filename) =>
            TryEnter(authority, filename, sole: true);

        // Bootstrap only: nobody is between claiming a slot and validating storage, and no
        // final close or sweep is probing, while the caller changes the WAL incarnation.
        // Other processes stay attached; reader leases and the structural fence protect them.
        internal static IDisposable TryEnterReset(SharedMemoryAuthority authority, string filename) =>
            TryEnter(authority, filename, sole: false);

        // One try: a checkpoint must not end here because its thread was interrupted.
        private static IDisposable TryEnter(SharedMemoryAuthority authority, string filename, bool sole)
        {
            var lease = new SharedMemoryTruncate(authority, filename);
            try
            {
                try { lease._held = UninterruptedLock.Finish(() => lease._bootstrap.WaitOne(0)); }
                catch (AbandonedMutexException) { lease._held = true; }
                if (!lease._held) { lease.Dispose(); return null; }
                // Bootstrap initialization, maintenance and final close can already
                // own exclusive DMS. Borrow it without downgrading their outer scope.
                if (sole && !authority.Locks.ExclusiveDms)
                {
                    if (!authority.Locks.TryExclusiveDms()) { lease.Dispose(); return null; }
                    lease._converted = true;
                }
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }

        public void Dispose()
        {
            try { if (_converted) { _authority.Locks.DowngradeDms(); _converted = false; } }
            finally
            {
                try { if (_held) { _bootstrap.ReleaseMutex(); _held = false; } }
                finally { _bootstrap.Dispose(); }
            }
        }
    }
}
#endif
