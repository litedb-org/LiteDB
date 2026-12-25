#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    /// <summary>What an exclusive request reads: the map, its declared dimensions, slot liveness and the requester's own slot.</summary>
    internal class SharedExclusiveRequestView
    {
        internal readonly SharedMemoryMap Map;
        internal readonly SharedMemoryEnvelope Header;
        internal readonly Func<int, bool> IsLive;
        internal readonly int OwnSlot;
        internal SharedExclusiveRequestView(SharedMemoryMap map, SharedMemoryEnvelope header, Func<int, bool> isLive, int ownSlot)
        { Map = map; Header = header; IsLive = isLive; OwnSlot = ownSlot; }
    }

    /// <summary>
    /// Design 7.3: the coordination file of a requester that is not a participant. Opened without
    /// creating anything; mapped under the bootstrap mutex and shared DMS, kept only on a Ready
    /// authority, unmapped before DMS is dropped.
    /// </summary>
    internal sealed class SharedRequesterView : SharedExclusiveRequestView, IDisposable
    {
        private readonly FileStream _file;
        private readonly DatabaseFileLock _lock;

        private SharedRequesterView(SharedMemoryMap map, SharedMemoryEnvelope header, FileStream file, DatabaseFileLock locks)
            : base(map, header, slot => locks.Conflicts(SharedRangeLocks.Liveness(slot)), -1)
        {
            _file = file;
            _lock = locks;
        }

        /// <summary>Null when there is no Ready authority to ask, or the request ran out of time.</summary>
        internal static SharedRequesterView TryOpen(EngineSettings settings, Stopwatch clock)
        {
            var path = SharedMemoryAuthority.PathFor(settings.Filename);
            DatabaseFileLock locks = null;
            Mutex bootstrap = null;
            try
            {
                // 1. Its own lock descriptor (on macOS the lock file), opened without creating either.
                try { locks = new DatabaseFileLock(path, false, false, createLockFile: false); }
                catch (Exception) { return null; }
                // An account that cannot create named mutexes cannot ask either: the refusal it got says more.
                try { bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(path) + ".Bootstrap"); }
                catch (IOException) { return null; }
                while (true)
                {
                    // 2. The bootstrap mutex: busy means a bootstrap, a close or a maintenance runs.
                    var left = SharedExclusiveRequest.Deadline - clock.Elapsed;
                    if (left <= TimeSpan.Zero) return null;
                    bool held;
                    try { held = SharedExclusiveRequest.WaitForBootstrap(bootstrap, left); }
                    catch (AbandonedMutexException) { held = true; }
                    if (!held) return null;
                    try
                    {
                        // 3. Shared DMS without waiting; failure: someone holds it exclusively.
                        if (locks.TryLock(SharedMemoryLayout.Dms, false))
                        {
                            SharedExclusiveRequest.Stage("dms");
                            var view = MapReady(settings, path, locks);
                            if (view != null)
                            {
                                locks = null; // the view owns the descriptor and drops DMS
                                return view;
                            }
                            // Not a Ready authority: drop DMS before the bootstrap mutex, so no
                            // opener ever meets a requester's DMS on a map that is not Ready.
                            locks.Unlock(SharedMemoryLayout.Dms);
                            return null;
                        }
                    }
                    finally { bootstrap.ReleaseMutex(); }
                    Thread.Sleep(SharedExclusiveRequest.RetryMilliseconds);
                }
            }
            finally
            {
                bootstrap?.Dispose();
                locks?.Dispose(); // drops DMS: nothing was kept
            }
        }

        // 4. Under the bootstrap mutex and shared DMS: nobody can change the length. Keep the map only
        // for a Ready authority with valid, equal envelopes and the declared length.
        private static SharedRequesterView MapReady(EngineSettings settings, string path, DatabaseFileLock locks)
        {
            FileStream file = null;
            SharedMemoryMap map = null;
            try
            {
                file = new FileStream(DatabaseFileIdentity.Open(path, false, false, writable: true), FileAccess.ReadWrite);
                if (DatabaseFileIdentity.Read(file.SafeFileHandle) != locks.Identity) return Fail(file, map);
                var length = file.Length;
                if (length < SharedMemoryLayout.Blocks || length > SharedMemoryEnvelope.MaximumSize) return Fail(file, map);
                map = new SharedMemoryMap(file, length);
                var a = map.Read(0, SharedMemoryLayout.EnvelopeBytes);
                var b = map.Read(SharedMemoryLayout.Page, SharedMemoryLayout.EnvelopeBytes);
                if (SharedMemoryEnvelope.IsZero(a) || !a.SequenceEqual(b)) return Fail(file, map);
                var header = SharedMemoryEnvelope.DecodeForReuse(a, settings.Filename, quiescent: false, strategy: settings.SharedMutexNameStrategy);
                if (header.Size != length || map.Load(SharedMemoryLayout.Control) != 1 || map.Load(SharedMemoryLayout.Control + 8) == 0)
                    return Fail(file, map);
                return new SharedRequesterView(map, header, file, locks);
            }
            catch (Exception) { return Fail(file, map); }
        }

        private static SharedRequesterView Fail(FileStream file, SharedMemoryMap map)
        {
            try { map?.Dispose(); } finally { file?.Dispose(); }
            return null;
        }

        public void Dispose()
        {
            // Unmap before dropping DMS (design 7.3 step 6).
            try { Map.Dispose(); }
            finally { try { _file.Dispose(); } finally { _lock.Dispose(); } }
        }
    }
}
#endif
