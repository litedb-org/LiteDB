using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Bind the physical one-file coordination file (<c>-shm</c>) to the data inode it
    /// coordinates. Every live participant holds one shared byte on the data file, chosen by
    /// the coordination file's device/inode (Windows: volume + file ID). Two processes that
    /// reach the same data file through different coordination files (a <c>-shm</c> bind
    /// mounted per container or mount namespace, or replaced under live participants) would
    /// each build a valid authority whose reader floors and DMS the other never sees. They
    /// now hold different bytes, and claim-before-probe refuses at least one of them.
    /// </summary>
    internal static class DatabaseCoordinationLock
    {
        // The fifth domain, after the four DatabasePathLock domains and below admission bytes.
        internal const long Start = 5 * DatabasePathLock.DomainLength;
        internal const long End = Start + DatabasePathLock.DomainLength;

        internal static long PointFor(string coordinationIdentity)
        {
            using var sha = SHA256.Create();
            var fingerprint = sha.ComputeHash(Encoding.UTF8.GetBytes(coordinationIdentity));
            ulong value = 0;
            for (var j = 7; j >= 0; j--) value = (value << 8) | fingerprint[j];
            return Start + (long)(value & (ulong)(DatabasePathLock.DomainLength - 1));
        }

        /// <summary>Claim this coordination file's byte, then refuse if any other one is held.</summary>
        internal static long Claim(DatabaseFileLock file, string coordinationIdentity)
        {
            var point = PointFor(coordinationIdentity);
            file.Lock(point, exclusive: false);
            // Claim before checking: different concurrent claimants may both fail, but
            // cannot both pass. A zero-length Unix range means through EOF, never empty.
            for (var attempt = 0; ; attempt++)
            {
                if (!((point > Start && file.Conflicts(Start, point - Start)) ||
                    (point + 1 < End && file.Conflicts(point + 1, End - point - 1))))
                    return point;
                // Windows has no lock query: Conflicts is a trial exclusive lock, and a peer's
                // trial over our byte (error 33) is transient. Unix F_OFD_GETLK takes nothing.
                if (!DatabaseFileIdentity.Windows || attempt >= WindowsProbeRetries) break;
                System.Threading.Thread.Sleep(WindowsProbeDelayMilliseconds);
            }
            file.Unlock(point);
            throw Split(file.Path);
        }

        // Bounded: at most about 100 ms before a persistent foreign byte is refused.
        internal const int WindowsProbeRetries = 20;
        internal const int WindowsProbeDelayMilliseconds = 5;

        internal static IOException Split(string filename) => new IOException(
            "Shared coordination split refused: '" + filename + "' is already in use through a different coordination " +
            "file than this process sees as '" + filename + "-shm'. Every process must reach the " +
            "same data file, WAL and coordination file (for example, do not bind-mount '-shm' separately per container " +
            "or mount namespace, and do not delete it while the database is open). Otherwise a checkpoint could reclaim " +
            "WAL pages that a reader using the other coordination file still needs.");
    }
}
