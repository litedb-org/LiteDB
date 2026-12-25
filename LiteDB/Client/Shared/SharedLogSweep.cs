#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The post-detach sweep (linger design v2.1 section 3.5). A final close tries the
    /// bootstrap mutex and exclusive DMS once, without waiting, while it is still attached.
    /// Two processes that leave together can both fail, and then nobody truncates the WAL.
    /// Detaching means dropping shared DMS, and among processes that leave one drops it last:
    /// a close that was not alone checks once more after it has detached, and the last one
    /// out finds nobody attached and empties the WAL through an ordinary cold open and close.
    /// Runs only for a writable participant with Shared linger enabled.
    /// </summary>
    internal static class SharedLogSweep
    {
        // An attach or another sweep holds the bootstrap mutex only briefly; a holder that
        // keeps it longer is attaching, and the duty is then its own.
#if DEBUG || TESTING
        internal static TimeSpan BootstrapWait = TimeSpan.FromSeconds(2); // tests shorten the bound
#else
        internal static readonly TimeSpan BootstrapWait = TimeSpan.FromSeconds(2);
#endif

        /// <summary>How a sweep ended. After <see cref="Swept"/> this process was the last to leave and the
        /// state of the WAL decides what is reported; after the others someone else is, or nothing is left.</summary>
        internal enum Result
        {
            /// <summary>Not this participant's: Shared linger off, or it cannot write.</summary>
            None,
            /// <summary>Nothing left to do: the WAL is empty or absent.</summary>
            Empty,
            /// <summary>The bootstrap mutex stayed busy for the bound: its holder is attaching or sweeping.</summary>
            Timeout,
            /// <summary>Another process is attached: the duty is its own when it leaves.</summary>
            Peer,
            /// <summary>Another file has the name now: never opened.</summary>
            Declined,
            /// <summary>The cold open and close ran alone. If the WAL still has content, the reason comes with it.</summary>
            Swept,
            /// <summary>An exception, already reported.</summary>
            Failed
        }

        /// <summary>
        /// The caller's final close has fully detached (slot cleared, mapping unmapped, DMS
        /// released) and still holds its native admission. Never throws. A participant no
        /// writable facade ever joined never sweeps: it never writes the database files.
        /// </summary>
        /// <param name="left">With <see cref="Result.Swept"/>: why the sweep's own close left content,
        /// if it did (one of <see cref="SharedIdleSkip"/>).</param>
        internal static Result Run(SharedMemoryReaderTable table, out string left)
        {
            left = null;
            var settings = table.Settings;
            // Writable access follows the most capable facade that attached (phase 3, W1-14-1),
            // not the captured settings of the facade that opened the participant first.
            if (settings.SharedLingerMilliseconds <= 0 || !table.WritableFinalClose) return Result.None;
            try
            {
                Stage("detached");
                // WAL truncation's one definition of empty: an emptied encrypted log keeps its preamble.
                if (settings.SharedLogIsEmpty()) return Result.Empty;
                // The wait below can last 2 s; never on the unchanged drain lane.
                SharedIdleTicker.LeavingQuickLane();
                var path = SharedMemoryAuthority.PathFor(settings.Filename);
                using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(path) + ".Bootstrap");
                var held = false;
                try
                {
                    try { held = WaitForBootstrap(bootstrap, BootstrapWait); }
                    catch (AbandonedMutexException) { held = true; }
                    if (!held)
                    {
                        // An attach or another sweep is running: that process is now attached or sweeping.
                        Reachability.Sometimes("refusal:linger-sweep-bootstrap-busy");
                        return Result.Timeout;
                    }
                    Stage("bootstrap");
                    // A descriptor of our own, never created here. Anyone attached holds
                    // shared DMS, and nobody can attach while we hold the bootstrap mutex.
                    using (var probe = new DatabaseFileLock(path, false, false))
                    {
                        if (!probe.TryLock(SharedMemoryLayout.Dms, true))
                        {
                            // Another process is attached: the duty is its own when it leaves.
                            Reachability.Sometimes("refusal:linger-sweep-peer-attached");
                            Stage("peer");
                            return Result.Peer;
                        }
                        probe.Unlock(SharedMemoryLayout.Dms);
                    }
                    // Never recover or checkpoint a different file that now has this name.
                    using (var current = DatabaseFileIdentity.Open(settings.Filename, true, false))
                        if (DatabaseFileIdentity.Read(current) != table.Admission.Identity) return Result.Declined;
                    Stage("alone");
                    // The existing first-opener bootstrap recovers; its last release is the
                    // existing final close, which checkpoints, truncates and retires.
                    // Like final close's own core, it never upgrades or rebuilds from here.
                    // Its release through ReleaseCold never lingers, sweeps or reports.
                    var cold = settings.Clone();
                    cold.ReadOnly = cold.ReadOnlyStorage = false;
                    cold.Upgrade = cold.AutoRebuild = false;
                    var close = SharedFinalCloseResult.Alone;
                    Exception failure = null;
                    SharedMemoryReaderTable.Open(cold, table.Admission).ReleaseCold((result, error) => { close = result; failure = error; });
                    // The cold close's error is this sweep's failure.
                    if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
                    Reachability.Sometimes("maintenance:linger-sweep");
                    Stage("swept");
                    // A holder of shared DMS appeared after the probe: not alone after all.
                    if (close == SharedFinalCloseResult.NotAlone) return Result.Peer;
                    // Alone: the last to leave. Whether content is left is for the report to see in
                    // the WAL itself, not in what the close believes; this is why, if it is.
                    left = close == SharedFinalCloseResult.CheckpointDisabled ? SharedIdleSkip.CheckpointDisabled : SharedIdleSkip.FinalCloseDeclined;
                    return Result.Swept;
                }
                finally { if (held) bootstrap.ReleaseMutex(); }
            }
            catch (Exception error)
            {
                // The WAL stays authoritative; the next opener recovers and truncates it.
                UninterruptedLock.HandBack(error);
                Reachability.Sometimes("refusal:linger-sweep-failed");
                SharedDiagnostics.Failed(settings.Filename, error);
                return Result.Failed;
            }
        }

        /// <summary>
        /// The sweep's bounded wait for the bootstrap mutex. Where named mutexes are file locks (macOS,
        /// Linux ARM64) a timed WaitOne would sleep in up to 100 ms steps and make every untimed waiter of
        /// that mutex poll too, so it polls with WaitOne(0) through <see cref="SharedNamedMutexWait"/>, as
        /// every other waiting site does. Throws <see cref="AbandonedMutexException"/> as WaitOne does.
        /// </summary>
        internal static bool WaitForBootstrap(Mutex bootstrap, TimeSpan wait) => SharedNamedMutexWait.WaitOne(bootstrap, wait);

#if DEBUG || TESTING
        /// <summary>Test injector: "detached" before anything is read, "bootstrap" holding the bootstrap
        /// mutex, "peer" when another process is attached, "alone" before and "swept" after the storage work.</summary>
        internal static Action<string> SweepStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void Stage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("SweepStage");
            SweepStage?.Invoke(stage);
#endif
        }
    }
}
#endif
