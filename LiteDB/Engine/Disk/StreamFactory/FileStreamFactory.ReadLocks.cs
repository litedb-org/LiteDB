using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using LiteDB.Utils;
using Microsoft.Win32.SafeHandles;

namespace LiteDB.Engine
{
    // On Unix .NET takes an advisory flock with every FileStream: exclusive for FileShare.None, which File.Create
    // and File.Copy over a file ask for, and shared for every other mode. So a read stream that stays open refuses
    // them, in every .NET process. It protects no LiteDB protocol (native admission and the mapped file do that).
    internal partial class FileStreamFactory
    {
        private const int LOCK_SH = 1, LOCK_NB = 4, LOCK_UN = 8;

        // The read streams of a mapped Shared core on Unix, a few per core: the pool keeps them until it is
        // disposed. Null for every other core.
        private readonly List<SafeFileHandle> _reads;

        private void TrackRead(FileStream stream)
        {
            if (_reads == null) return;
            var handle = stream.SafeFileHandle;
            using (UninterruptedLock.Enter(_reads))
            {
                _reads.RemoveAll(read => read.IsClosed);
                _reads.Add(handle);
            }
        }

        /// <summary>
        /// Give up the flock of every open read stream, or take it again. False when it cannot be taken because
        /// somebody has the file open exclusively now: then none is held.
        /// </summary>
        internal bool HoldReadLocks(bool hold)
        {
            if (_reads == null || !NativeLibc.TryGetFileLock(out _, out var flock, out _)) return true;
            using (UninterruptedLock.Enter(_reads))
            {
                foreach (var read in _reads)
                {
                    if (Lock(flock, read, hold ? LOCK_SH | LOCK_NB : LOCK_UN)) continue;
                    foreach (var held in _reads) Lock(flock, held, LOCK_UN);
                    return false;
                }
                return true;
            }
        }

        // Like .NET, only "somebody else holds it" counts: a file system without flock refuses nobody.
        private static bool Lock(NativeLibc.FlockCall flock, SafeFileHandle handle, int operation)
        {
            var added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                return flock((int)handle.DangerousGetHandle(), operation) == 0 ||
                    Marshal.GetLastWin32Error() != (RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? 35 : 11);
            }
            catch (ObjectDisposedException) { return true; }
            finally { if (added) handle.DangerousRelease(); }
        }
    }
}
