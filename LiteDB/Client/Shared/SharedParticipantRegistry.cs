#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Direct;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // Only open/final lifetime edges visit the registry. Slow initialization is
    // serialized per identity, never while holding a global dictionary monitor.
    internal static class SharedParticipantRegistry
    {
        private static readonly ConcurrentDictionary<string, Entry> Entries = new ConcurrentDictionary<string, Entry>();
        private sealed class Entry
        {
            internal readonly object Gate = new object();
            internal volatile SharedMemoryReaderTable Table;
            internal Thread Initializer;
            internal volatile bool Retired;
        }

        // A connection that can take the writer tenure (SharedEngine.UsesMappedTenure; every facade here is one-file).
        private static bool Writable(EngineSettings settings) => !settings.ReadOnly && !settings.ReadOnlyStorage;

        internal static SharedMemoryReaders Attach(EngineSettings settings)
        {
            // A connection parked in an idle participant that this opener reuses without adopting it
            // (other settings, design 6.3) is disposed once the opener is attached, outside every gate.
            SharedEngine evicted = null;
            using var reports = CloseReports.Defer();
            try { return Attach(settings, ref evicted); }
            finally { SharedMemoryReaderTable.DisposeEvicted(evicted); }
        }

        private static SharedMemoryReaders Attach(EngineSettings settings, ref SharedEngine evicted)
        {
            // SharedEngine already holds validated native admission through this
            // entire attach. Retain that owner instead of reopening/qualifying
            // the same file twice inside one protected construction.
            using var admission = settings.SharedAdmission?.Retain() ?? NativeAdmission.Open(settings, true);
            // Keep the stable canonical namespace key across exclusive replacement.
            var identity = settings.Filename;
            while (true)
            {
                var entry = Entries.GetOrAdd(identity, _ => new Entry());
                lock (entry.Gate)
                {
                    if (entry.Retired) continue;
                    if (entry.Initializer == Thread.CurrentThread)
                        throw new InvalidOperationException("Recursive Shared participant initialization is unsupported.");
                    var table = entry.Table;
                    if (table != null)
                    {
                        if (table.TryBeginInspection())
                        {
                            // A drain can begin while this runs (the tick, the cap); the inspection
                            // keeps the map, admission and stamp valid until it ends. Release only
                            // after it ended: a close waits for every inspection.
                            var release = false;
                            var mismatch = SharedIdleMismatch.None;
                            try { release = !Inspect(table, settings, admission.Identity, checkCompatible: true, out mismatch); }
                            finally { table.EndInspection(); }
                            if (release && table.ReleaseIdle()) continue;
                            if (mismatch != SharedIdleMismatch.None && table.ReleaseIdle(known: mismatch)) continue;
                            Stage("validated");
                        }
                        if (!table.TryRetain(out evicted)) { Retire(identity, entry); continue; }
                        Stage("retained");
                        try
                        {
                            RequireCompatible(table, settings);
                            var readers = new SharedMemoryReaders(table, Writable(settings));
                            table.NoteAccess(settings);
                            return readers;
                        }
                        catch { table.Release(); throw; }
                    }
                    entry.Initializer = Thread.CurrentThread;
                    ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
                    try
                    {
                        table = SharedMemoryReaderTable.Open(settings, admission);
                        table.ClosedCallback = () => Retire(identity, entry);
                        entry.Table = table;
                        try { return new SharedMemoryReaders(table, Writable(settings)); }
                        catch { table.Release(); throw; }
                    }
                    catch (Exception error) { Retire(identity, entry); failure = ExceptionDispatchInfo.Capture(error); }
                    finally { entry.Initializer = null; }
                    failure.Throw();
                }
            }
        }

        /// <summary>
        /// Inspect an idle participant before reuse (inside an inspection). False: release it, the opener
        /// bootstraps independently. True with a mismatch: release it with that verdict (design v2 4.3).
        /// </summary>
        private static bool Inspect(SharedMemoryReaderTable table, EngineSettings settings, string admissionIdentity, bool checkCompatible,
            out SharedIdleMismatch mismatch)
        {
            mismatch = SharedIdleMismatch.None;
            Stage("inspecting");
            try
            {
                if (checkCompatible) RequireCompatible(table, settings);
                // A remote writer can die while we linger. A writable
                // opener must independently recover an uncertain image;
                // retaining the old bootstrap cannot certify that repair.
                if (!settings.ReadOnly && !table.Settings.ReadOnly &&
                    (!table.Reads.TryRead(out _) || table.Authority.Map.Load(SharedMemoryLayout.WriterOwner) != 0)) return false;
            }
            catch (InvalidOperationException) { return false; }
            // Another password: the file may have been replaced since. The cold open says what is wrong with it.
            catch (LiteException) { return false; }
            // Never reuse anything retained across the interval unless the
            // files at the path are still the stamped ones (design v2 4.2).
            mismatch = admissionIdentity != null && admissionIdentity != table.Admission.Identity
                ? SharedIdleMismatch.Foreign : table.ValidateIdle();
            return true;
        }

        /// <summary>
        /// Connection reuse (design v2.3 6.3): the connection parked in this file's idle participant, when
        /// the opener's settings equal the ones it was constructed from and the files at the path are still
        /// the stamped ones. The lookup key is the fingerprint's canonical path (symlinks resolved, the
        /// volume's own case), the participant registry's key: every spelling of the file finds it (S8).
        /// An alias with a WAL of its own is left to the cold open, which refuses it. A mismatch of settings changes nothing here: the normal
        /// attach then reuses the participant and evicts the parked connection. A mismatch of files
        /// releases the participant (with its parked connection), as an attach would.
        /// </summary>
        internal static SharedEngine TryAdopt(EngineSettings settings, EngineSettingsFingerprint fingerprint)
        {
            if (fingerprint == null || settings.SharedLinger <= 0) return null;
            // The registry key is the canonical path, and so is the fingerprint's filename: any spelling of the
            // file (a linked directory or file, another case on a case-insensitive volume) finds the participant.
            var path = fingerprint.Path;
            string original;
            try
            {
                original = System.IO.Path.GetFullPath(settings.Filename);
                // An alias whose own WAL is not the file's: the cold open refuses it; adoption must not bypass that.
                if (path == null || NativeAdmission.AliasHasSeparateLog(original, path)) return null;
            }
            catch (Exception) { return null; }
            if (!Entries.TryGetValue(path, out var entry)) return null;
            SharedEngine adopted;
            lock (entry.Gate)
            {
                if (entry.Retired || entry.Initializer != null) return null;
                var table = entry.Table;
                if (table == null || !table.ParkedMatches(fingerprint) || !table.TryBeginInspection()) return null;
                bool reusable;
                SharedIdleMismatch mismatch;
                // Settings equal the parked connection's, which this participant admitted: no compatibility
                // check. The files at the opener's path are validated (the path is the participant's), and,
                // as a cold opener's native admission would, the file at the path must be the one the
                // participant's admission holds, independently of the stamp.
                try { reusable = Inspect(table, settings, OpenerIdentity(original), checkCompatible: false, out mismatch); }
                finally { table.EndInspection(); }
                if (!reusable) { table.ReleaseIdle(); return null; }
                if (mismatch != SharedIdleMismatch.None) { table.ReleaseIdle(known: mismatch); return null; }
                Stage("validated");
                adopted = table.TryAdoptParked(fingerprint, settings);
                if (adopted == null) return null;
                Stage("retained");
            }
            adopted.Adopted();
            return adopted;
        }

        // The identity of the file at the opener's path; one that cannot be read never matches.
        private static string OpenerIdentity(string path)
        {
            try
            {
                using var handle = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
                return DatabaseFileIdentity.Read(handle);
            }
            catch (Exception) { return "unreadable"; }
        }

#if DEBUG || TESTING
        /// <summary>Tests: "validated" (an idle participant passed validation, not yet retained), "retained", "exit-visited" (exit or unload released one entry).</summary>
        internal static Action<string> AttachStage;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void Stage(string stage)
        {
#if DEBUG || TESTING
            LiteDB.Utils.Reachability.FaultPoint("AttachStage");
            AttachStage?.Invoke(stage);
#endif
        }

        static SharedParticipantRegistry()
        {
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            Context.Unloading += OnUnloading;
        }

        private static readonly System.Runtime.Loader.AssemblyLoadContext Context =
            System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(SharedParticipantRegistry).Assembly);

        private static void OnUnloading(System.Runtime.Loader.AssemblyLoadContext _)
        {
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            ReleaseOnExit();
        }

        private static void OnProcessExit(object sender, EventArgs args) => ReleaseOnExit();

        // At exit and unload, drains that already run on the worker are waited for this long in all.
        internal static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The ticker found this load context unloading although the Unloading handler below never
        /// ran (it was subscribed while the event was being raised): do what that handler does.
        /// </summary>
        internal static void ReleaseAfterUnload()
        {
            // The subscription made while the event was being raised stays in the context's own
            // handler list, and an unloading context is held until its code can be collected: a
            // handler into that code would keep it alive for good.
            Context.Unloading -= OnUnloading;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            ReleaseOnExit();
        }

        private static void ReleaseOnExit()
        {
            var deadline = Environment.TickCount64 + (long)ExitWait.TotalMilliseconds;
            TimeSpan Remaining() => TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));
            try
            {
                // First refuse new idle entries: a last release behind the scan then closes at once
                // instead of registering a participant nobody will release.
                SharedIdleTicker.BeginShutdown();
                foreach (var entry in Entries.Values)
                {
                    try { entry.Table?.ReleaseIdle(idleCloseBound: Remaining()); }
                    catch (Exception) { /* Exit is best effort; OS locks die with the process. */ }
                    try { Stage("exit-visited"); }
                    catch (Exception) { /* A test hook never fails exit. */ }
                }
            }
            finally
            {
                // Unconditionally, also after a failed release: a timer or worker left behind would
                // keep a collectible load context alive.
                SharedIdleTicker.Shutdown(Remaining());
            }
        }

        internal static bool ReleaseIdle(string filename, bool waitForClose = true, bool waitForIdleClose = true)
        {
            var identity = DatabaseFileIdentity.CanonicalPath(System.IO.Path.GetFullPath(filename));
            return Entries.TryGetValue(identity, out var entry) &&
                entry.Table?.ReleaseIdle(waitForClose, waitForIdleClose: waitForIdleClose) == true;
        }

        /// <summary>
        /// An open's own release of this process's idle participant (<see cref="ReleaseIdle"/>). With no
        /// registered entry, <see cref="ReleaseIdle"/> finds none for any identity and returns false:
        /// skip its canonical lookup, a realpath walk or a CreateFileW and GetFinalPathNameByHandleW
        /// on every Direct and legacy Shared open. A lookup failure would refuse only an open whose
        /// normalization and admission canonicalize the same name again.
        /// </summary>
        internal static bool ReleaseIdleForOpen(string filename, bool waitForClose, bool waitForIdleClose = true) =>
            !Entries.IsEmpty && ReleaseIdle(filename, waitForClose, waitForIdleClose);

#if DEBUG || TESTING
        internal static bool IsEmpty => Entries.IsEmpty;
#endif

        /// <summary>
        /// Before an exclusive-family open, with no lock held: release this process's idle
        /// participant, or wait (bounded) for its close that already began from idle.
        /// </summary>
        internal static void ReleaseIdleBeforeExclusive(EngineSettings settings)
        {
            if (!NativeAdmission.IsFile(settings)) return;
            ReleaseIdleForOpen(settings.Filename, waitForClose: false);
        }

        /// <summary>
        /// Run an open that takes native admission, with no lock held. This process's idle participant holds the
        /// file under the path it was opened with. When the file was moved since, the open at the new path finds it
        /// only by the file's identity, and when it was replaced or deleted, the open at the old path only by that
        /// path. Both are refused, and the refusal names it: release that participant, or wait for its close that began
        /// from idle, and open once more. One in use stays, and so does the refusal.
        /// </summary>
        internal static T OpenAfterMove<T>(Func<T> open)
        {
            string previous;
            try { return open(); }
            catch (System.IO.IOException error) when (NativeAdmission.PreviousPath(error) != null) { previous = NativeAdmission.PreviousPath(error); }
            LiteDB.Utils.Reachability.Sometimes("situation:linger-released-at-previous-path");
            if (Entries.TryGetValue(previous, out var entry)) entry.Table?.ReleaseIdle(waitForClose: false);
            return open();
        }

        internal static void ReleaseAllIdle()
        {
            foreach (var entry in Entries.Values) entry.Table?.ReleaseIdle();
        }

        // Test cleanup uses registered database names rather than enumerating
        // sidecars that final-close may delete, or following malformed aliases.
#if DEBUG || TESTING
        internal static void ReleaseIdleInDirectory(string directory)
        {
            var prefix = DatabaseFileIdentity.CanonicalPath(System.IO.Path.GetFullPath(directory))
                .TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            var comparison = DatabaseFileIdentity.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var pair in Entries)
                if (pair.Key.StartsWith(prefix, comparison)) pair.Value.Table?.ReleaseIdle();
        }
#endif

        private static void Retire(string identity, Entry entry)
        {
            entry.Retired = true;
            // Conditional removal cannot erase a successor entry after close/retry.
            ((ICollection<KeyValuePair<string, Entry>>)Entries).Remove(new KeyValuePair<string, Entry>(identity, entry));
        }

        private static void RequireCompatible(SharedMemoryReaderTable table, EngineSettings requested)
        {
            var captured = table.Settings;
            DirectHostSettings.RequirePassword(captured.Password, requested.Password);
            var opening = requested.Clone();
            // Compared here: the table keeps the first facade's transform weakly.
            opening.ReadTransform = null;
            // Access is enforced by each facade's own core/snapshot settings.
            // The table owns coordination, not a shared writable storage core.
            // Final close follows the most capable access that attached (NoteAccess),
            // not this first table's captured ReadOnly.
            opening.ReadOnly = captured.ReadOnly;
            // A sort-spill TempStream belongs to each facade's own core (CreateEngine uses the facade's
            // settings), as on the lease-file path. Direct's same-stream rule guards one shared engine.
            opening.TempStream = captured.TempStream;
            // LegacyIndexScan is not compared: it acts in each facade's own core, which refuses an unmigrated file itself.
            opening.EffectiveCheckpointSyncs();
            Func<string, BsonValue, BsonValue> transform = null;
            var option = table.HasReadTransform && !table.ReadTransform.TryGetTarget(out transform) || !ReferenceEquals(transform, requested.ReadTransform)
                ? nameof(EngineSettings.ReadTransform)
                : DirectHostSettings.FirstDifference(captured, opening, captured.Collation.ToString()) ??
                  (captured.SharedLinger != requested.SharedLinger ? nameof(EngineSettings.SharedLinger)
                  : captured.SharedMutexNameStrategy != requested.SharedMutexNameStrategy ? nameof(EngineSettings.SharedMutexNameStrategy)
                  : !ReferenceEquals(captured.SharedReaderFiles, requested.SharedReaderFiles) ? nameof(EngineSettings.SharedReaderFiles) : null);
            if (option != null) throw new InvalidOperationException("Incompatible Shared engine settings for an already-open physical database: " +
                option + " differs. Close all facades and results before changing settings.");
            // Capacity/size requests deliberately do not participate: live header
            // declarations win for every later opener, including local facades.
        }
    }
}
#endif
