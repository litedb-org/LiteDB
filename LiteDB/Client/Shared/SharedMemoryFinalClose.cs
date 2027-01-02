#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>How a final close ended: what it owes afterwards (a sweep, a report).</summary>
    internal enum SharedFinalCloseResult
    {
        /// <summary>Alone: the last to leave. It finished, or it left storage as it was (uncertain
        /// fence, main mutex not available, another file at the path, a core that closed without
        /// publishing, an error the caller also gets). Which of these does not matter afterwards:
        /// whether the WAL still has content decides what is reported.</summary>
        Alone,
        /// <summary>Another process is attached or attaching: nothing done, and not the last to leave.</summary>
        NotAlone,
        /// <summary>Alone, storage opened and closed, and CHECKPOINT = 0 (told apart only when the close is reported).</summary>
        CheckpointDisabled,
        /// <summary>An idle drain whose difference no coordinated writer explains: foreign files, untouched.</summary>
        Foreign,
        /// <summary>An idle drain whose content words never moved: no storage opened, authority retired.
        /// Whatever is in the WAL then was not put there by a coordinated writer.</summary>
        Unchanged
    }

    internal static class SharedMemoryFinalClose
    {
        // The last reference includes facades, generations, requests and holders.
        // No local caller can still use the cache or enter a writable core here.
        /// <param name="table">The participant whose last reference was released.</param>
        /// <param name="idle">The stamp of an idle participant that drains. Its files either still
        /// matched it (nothing was written since: like a read-only participant it only retires the
        /// authority) or <paramref name="coordinated"/> says a coordinated writer changed them.</param>
        /// <param name="coordinated">The drain's validation found a coordinated mismatch.</param>
        /// <param name="failure">The error that ended the close, if one did; it is never thrown.</param>
        /// <param name="detailed">Somebody reports this close: tell CHECKPOINT = 0 apart from done.</param>
        private static bool TryRebind(SharedMemoryAuthority authority, string identity)
        {
            try { authority.Rebind(identity); return true; }
            catch (IOException) { return false; }
        }

        internal static SharedFinalCloseResult Run(SharedMemoryReaderTable table, out Exception failure,
            SharedIdleStamp idle = null, bool coordinated = false, bool detailed = false)
        {
            failure = null;
            var disabled = false;
            var opened = false;
            var authority = table.Authority;
            using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(
                SharedMemoryAuthority.PathFor(table.Settings.Filename)) + ".Bootstrap");
            var held = false;
            var mainHeld = false;
            // Main and, on Unix, its lock file: a peer whose named mutex lives in another store still excludes us.
            using var main = new SharedMainMutex(table.Settings);
            try
            {
                Stage("begin");
                try { held = UninterruptedLock.Finish(() => bootstrap.WaitOne(0)); } catch (AbandonedMutexException) { held = true; }
                if (!held || !authority.Locks.TryExclusiveDms()) return SharedFinalCloseResult.NotAlone;
                Stage("exclusive");
                // An interrupted/stopped core's uncertain fence is repaired only by
                // the next ordinary protected opener, never blessed by its disposal.
                if (SharedMemoryReaderTable.Scan(authority) == null)
                {
                    table.RefuseFinalClose();
                    return SharedFinalCloseResult.Alone;
                }
                var abandoned = false;
                var waited = System.Diagnostics.Stopwatch.StartNew();
                mainHeld = UninterruptedLock.Finish(() =>
                {
                    var left = TimeSpan.FromSeconds(2) - waited.Elapsed;
                    return main.TryEnter(left > TimeSpan.Zero ? left : TimeSpan.Zero, out abandoned);
                });
                if (abandoned) table.RefuseFinalClose();
                if (!mainHeld || abandoned) return SharedFinalCloseResult.Alone;
                Stage("main");
                // A disposed facade may linger after POSIX unlink/replacement.
                // Final close must never create a new file at that old name or
                // checkpoint its retained WAL into a different physical file.
                try
                {
                    using var current = DatabaseFileIdentity.Open(table.Settings.Filename, true, false);
                    if (DatabaseFileIdentity.Read(current) != table.Admission.Identity) return SharedFinalCloseResult.Alone;
                }
                // The files were moved or deleted: nothing to checkpoint into, as with another file at the path.
                catch (Exception gone) when (gone is FileNotFoundException || gone is DirectoryNotFoundException) { return SharedFinalCloseResult.Alone; }
                // The stamp was compared before this close became exclusive. Nobody else is
                // attached now, so the content words are final, and they alone decide whether an
                // idle drain opens storage. Moved: a process committed and could not truncate
                // next to us (its own sweep saw us attached), so its WAL is ours to finish, also
                // when it landed after a validation that still matched. Not moved although the
                // validation saw a difference next to a writer in flight: that writer committed
                // nothing, so the difference is foreign. Never open or retire over foreign files.
                // Q2: an idle participant that went idle with synced WAL content (an opted-out last
                // writable leaver) completes the data file here, as the idle checkpoint it deferred would have,
                // when its files still matched the stamp. A coordinated mismatch whose words never moved is
                // foreign as above, WAL stamp or not: its WAL stays, synced, for the next opener.
                var storage = opened = idle == null || !idle.SameContent(authority.Map) || (idle.HasLog && !coordinated);
                // An idle participant gave up its coordination binding: bind again before storage.
                // Refused, another process coordinates through another -shm: the files are foreign.
                if (storage && !TryRebind(authority, table.Admission.Identity))
                {
                    opened = false;
                    return SharedFinalCloseResult.Foreign;
                }
                if (coordinated && !storage)
                {
                    Reachability.Sometimes("situation:linger-foreign-drain");
                    return SharedFinalCloseResult.Foreign;
                }
                // A writable facade that joined a read-only first table leaves its commits
                // to this close as well: completeness follows the writable access, not the
                // captured settings of whichever facade opened the table first.
                if (storage && table.WritableFinalClose)
                {
                    // An idle drain queued as unchanged found moved words: its checkpoint must not
                    // hold up the unchanged drains queued behind it.
                    if (idle != null) SharedIdleTicker.LeavingQuickLane();
                    var settings = table.Settings.Clone();
                    settings.ReadOnly = false;
                    settings.ReadOnlyStorage = false;
                    settings.Upgrade = settings.AutoRebuild = false;
                    settings.SharedMaintenance = null;
                    settings.SharedAdmission = table.Admission;
                    settings.SharedReaderVersions = () => Array.Empty<int>();
                    settings.CoordinationSignals = table;
                    settings.DurableCommitPublication = table.PublishDurableCommit;
                    table.EnterWriter();
                    var publish = false;
                    LiteEngine core = null;
                    try
                    {
                        settings.SharedWriterTenure = table.WriterTenure;
                        table.BeginOpenRecovery();
                        Stage("write");
                        core = new LiteEngine(settings);
                        core.SyncSharedRecovery();
                        table.Opened(core.ReadVersion);
                        Stage("opened");
                        // CHECKPOINT = 0 leaves the WAL in place by the user's choice; only a
                        // lingering participant reports why.
                        table.CheckpointOff = core.CheckpointOff;
                        disabled = detailed && core.Pragma(Pragmas.CHECKPOINT).AsInt32 <= 0;
                        var errors = core.Close(final: true);
                        if (errors.Count != 0) failure = errors.Count == 1 ? errors[0] : new AggregateException(errors);
                        publish = !core.StorageUncertain && errors.Count == 0;
                        Stage("checkpointed");
                    }
                    finally
                    {
                        try { core?.Close(checkpoint: false); }
                        finally { table.ExitWriter(publish); }
                    }
                    if (!publish) return SharedFinalCloseResult.Alone;
                }
                // Keep valid envelopes/dimensions for P2-G reuse. Not-Ready prevents
                // admission until an independent next opener validates DB and WAL.
                authority.Map.Store(SharedMemoryLayout.FastAdmissionDisabled, 1);
                Stage("disabled");
                authority.Map.Store(SharedMemoryLayout.Control, 0);
                Stage("retired");
                SharedWakeSignal.Retire(authority.Header.Authority);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is LiteException)
            {
                // Preserve DB/WAL and uncertain fences. Dispose remains best effort.
                failure = error;
                return SharedFinalCloseResult.Alone;
            }
            finally
            {
                try { if (mainHeld) { main.Exit(); Stage("main-released"); } }
                finally
                {
                    // Return the slot and DMS after WRITE and main but before
                    // bootstrap: no opener can find a retired map behind our DMS.
                    try { if (held) authority.Dispose(); }
                    finally { if (held) bootstrap.ReleaseMutex(); }
                }
            }
            if (idle != null && !opened) return SharedFinalCloseResult.Unchanged;
            return disabled ? SharedFinalCloseResult.CheckpointDisabled : SharedFinalCloseResult.Alone;
        }
#if DEBUG || TESTING
        internal static Action<string> FinalCloseStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        internal static void Stage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("FinalCloseStage");
            FinalCloseStage?.Invoke(stage);
#endif
        }
    }
}
#endif
