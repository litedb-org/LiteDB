#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Decides when a WAL that a reader keeps from being emptied is worth an event, and for how
    /// long this process has seen the same oldest snapshot. One per process participant, used
    /// only by the writer tenure's checkpoint (under the main mutex).
    /// </summary>
    internal sealed class SharedWalReport
    {
        /// <summary>The WAL is reported once it holds this many checkpoint sizes.</summary>
        internal const int ReportMultiple = 4;
        /// <summary>A held WAL is reported again when it has grown by this factor.</summary>
        internal const int RepeatGrowth = 2;
        /// <summary>...or when this long has passed since the last report.</summary>
        internal const long RepeatMilliseconds = 60_000;

        private int _oldest = -1;
        private long _resets = -1;
        private long _since;
        private long _reportedBytes;
        private long _reportedAt;

        /// <summary>
        /// Whether to report a held WAL of <paramref name="walBytes"/> now.
        /// <paramref name="reportedBytes"/> is the size at the last report, 0 if none; a WAL
        /// smaller than that was emptied in between and is a new episode.
        /// </summary>
        internal static bool Due(long walBytes, long checkpointBytes, long reportedBytes, long millisecondsSinceReport)
        {
            if (checkpointBytes <= 0 || walBytes / ReportMultiple < checkpointBytes) return false;
            if (reportedBytes == 0 || walBytes < reportedBytes) return true;
            return walBytes / RepeatGrowth >= reportedBytes || millisecondsSinceReport >= RepeatMilliseconds;
        }

        /// <summary>
        /// A waiting checkpoint attempt ended with the WAL in place because the snapshot at
        /// <paramref name="oldestVersion"/> is still open somewhere.
        /// </summary>
        internal void Held(SharedMemoryAuthority authority, string filename, long walBytes, long checkpointBytes, int oldestVersion)
        {
            var now = Stopwatch.GetTimestamp();
            // Versions start again at 0 when any process empties the WAL, and every such reset
            // moves the mapped reset epoch. A snapshot is the same one only within one WAL
            // incarnation; a new incarnation is a new episode: new age, nothing reported yet.
            var resets = ResetEpoch(authority);
            if (resets != _resets)
            {
                _resets = resets;
                _oldest = -1;
                _reportedBytes = 0;
                _reportedAt = 0;
            }
            if (oldestVersion != _oldest)
            {
                _oldest = oldestVersion;
                _since = now;
            }
            var sinceReport = _reportedBytes == 0 ? 0 : Milliseconds(now - _reportedAt);
            if (!Due(walBytes, checkpointBytes, _reportedBytes, sinceReport)) return;
            _reportedBytes = walBytes;
            _reportedAt = now;
            try
            {
                SharedDiagnostics.Log.WalHeldByReader(filename ?? "", walBytes, checkpointBytes,
                    Milliseconds(now - _since), Holder(authority, oldestVersion));
            }
            catch (Exception) { /* Diagnostics are best effort: a checkpoint never fails for them. */ }
        }

        private static long Milliseconds(long ticks) => ticks * 1000 / Stopwatch.Frequency;

        private static long ResetEpoch(SharedMemoryAuthority authority)
        {
            try { return authority.Map.Load(SharedMemoryLayout.ResetEpoch); }
            catch (Exception) { return -1; /* A failing mapping: treat as unknown, a new episode. */ }
        }

        // The first ready slot that publishes this version; its block stores the process id.
        private static int Holder(SharedMemoryAuthority authority, int version)
        {
            try
            {
                var packed = (long)(((ulong)(uint)~version << 32) | (uint)version);
                for (var process = 0; process < authority.Header.Processes; process++)
                {
                    var block = SharedMemoryLayout.Blocks + (long)process * authority.Header.Stride;
                    if (authority.Map.Load(block) != 1) continue;
                    for (var generation = 0; generation < authority.Header.Generations; generation++)
                        if (authority.Map.Load(block + SharedMemoryLayout.ReaderOffset + generation * 8L) == packed)
                            return (int)authority.Map.Load(block + 48);
                }
            }
            catch (Exception) { /* The mapping can be going away under a failing participant. */ }
            return 0;
        }
    }
}
#endif
