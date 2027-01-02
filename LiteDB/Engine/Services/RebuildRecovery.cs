using System;
using System.IO;
using System.Linq;
using System.Text;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    /// <summary>
    /// Guards file-backed opens while rebuild installation has no confirmed live database.
    /// The marker is deliberately not an automatic recovery journal: its presence alone
    /// blocks opens, even when a crash or failed write left its diagnostic text incomplete.
    /// </summary>
    internal static class RebuildRecovery
    {
        private const int MarkerDeleteTimeoutSeconds = 5;
#if DEBUG || TESTING
        internal static TimeSpan DescriptorTimeout = TimeSpan.FromSeconds(5); // tests shorten it
#else
        private static readonly TimeSpan DescriptorTimeout = TimeSpan.FromSeconds(5);
#endif

        internal static string GetMarkerFilename(string filename) => FileHelper.GetSuffixFile(filename, "-rebuild", false);

        internal static void EnsureAvailable(EngineSettings settings, string canonicalFilename = null)
        {
            if (settings.DataStream != null || string.IsNullOrEmpty(settings.Filename) ||
                settings.Filename == ":memory:" || settings.Filename == ":temp:") return;

            // Guard lookup, exact-path validation and bootstrap must share the
            // same namespace, even before admission or while the live name is absent.
            string filename;
            try { filename = canonicalFilename ?? LiteDB.Client.Shared.DatabaseFileIdentity.CanonicalPath(settings.Filename); }
            catch (DirectoryNotFoundException) { return; } // no guard can exist in an absent parent
            var marker = GetMarkerFilename(filename);
            if (!MarkerExists(settings, marker)) return;

            // The guard of a rebuild that another thread or process is just installing goes away by itself. Every
            // rebuild holds the path fence for as long as its guard exists: a guard that is still there inside
            // the fence was left behind. A rebuild that takes longer than the fence waits is reported as busy.
            using var fence = LiteDB.Client.Shared.NativeAdmission.EnterPathOfRebuild(filename);
            if (fence != null && !MarkerExists(settings, marker)) return;

            if (settings.SharedOneFile)
            {
                var recovery = settings.Clone();
                recovery.Filename = filename;
                if (MappedRebuildRecovery.TryRecover(recovery)) return;
            }

            Reachability.Sometimes("refusal:rebuild-incomplete-marker");
            throw new LiteException(LiteException.REBUILD_INCOMPLETE,
                "Rebuild recovery is incomplete. Database access is blocked by '{0}', which names the files involved. " +
                "Preserve all of them. The original database is its data file together with its log file, and each of the two " +
                "can be at its live name or at its backup name: a backup that exists is the original. Put both back at their " +
                "live names before removing this marker. The data file without its log can miss committed transactions.", marker);
        }

        private static bool MarkerExists(EngineSettings settings, string marker)
        {
            try
            {
                // FileInfo returns -1 for absence without throwing on every open,
                // but still throws on access/IO errors. File.Exists would hide those
                // errors and could admit an incompletely installed database.
                if (new FileInfo(marker).Attributes == (FileAttributes)(-1)) return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (PathTooLongException)
            {
                // The sidecar name can exceed a limit even when the data/WAL names
                // fit. Establish absence by listing the parent, not by ignoring IO
                // errors. Conservative case/Unicode matching also covers aliases.
                var directory = Path.GetDirectoryName(Path.GetFullPath(settings.Filename));
                var name = Path.GetFileName(marker).Normalize();
                if (!Directory.EnumerateFileSystemEntries(directory).Any(entry =>
                    string.Equals(Path.GetFileName(entry).Normalize(), name, StringComparison.OrdinalIgnoreCase))) return false;
            }
            return true;
        }

        /// <summary>
        /// Publish the marker. <paramref name="callerLog"/> is the copy of a caller's log stream, if any: with the backup of
        /// the data file it is the original. Returns whether every later sync has to succeed (see <see cref="Sync"/>).
        /// </summary>
        internal static bool Begin(EngineSettings settings, string backup, string backupLog, string candidate, string callerLog = null)
        {
            if (settings.SharedOneFile)
            {
                MappedRebuildRecovery.Begin(settings, backup, backupLog, candidate);
                return true;
            }
            return Begin(settings.Filename, backup, callerLog ?? backupLog, candidate);
        }

        private static bool Begin(string filename, string backup, string backupLog, string candidate)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("before-recovery-marker");
            RebuildService.SimulateInstallFailure?.Invoke("before-recovery-marker");
#endif
            // Never overwrite another installation's marker. If creation or flushing
            // fails, no database file has moved: the marker guards nothing, and this call takes it
            // away again. One that stays, or that a crash left partially written, stays blocking.
            var marker = GetMarkerFilename(filename);
            var created = false;
            try
            {
                using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    // Whoever may use the database must be able to read what blocks it.
                    LiteDB.Client.Shared.DatabaseFileRights.Copy(marker, filename);
                    var bytes = Encoding.UTF8.GetBytes("LiteDB rebuild recovery\n" +
                        "Data: " + Path.GetFullPath(filename) + "\n" +
                        "WAL: " + Path.GetFullPath(FileHelper.GetLogFile(filename)) + "\n" +
                        "Backup data: " + Path.GetFullPath(backup) + "\n" +
                        "Backup WAL: " + Path.GetFullPath(backupLog) + "\n" +
                        "Replacement: " + Path.GetFullPath(candidate) + "\n");
                    stream.Write(bytes, 0, bytes.Length);
#if DEBUG || TESTING
                    Reachability.FaultPoint("before-recovery-marker-flush");
                    RebuildService.SimulateInstallFailure?.Invoke("before-recovery-marker-flush");
#endif
                    stream.FlushToDisk();
                }
                // The marker must survive a power loss that keeps any of the renames it guards.
                return Sync(filename, required: false);
            }
            catch
            {
                // Nothing has moved: do not lock an intact database. A marker that stays keeps it blocked.
                if (created) Retract(marker);
                throw;
            }
        }

        private static void Delete(string marker, int timeoutSeconds)
        {
            var limit = System.Diagnostics.Stopwatch.StartNew();
            FileHelper.Exec(timeoutSeconds, () =>
            {
                RebuildService.Simulate(marker, null);
                File.Delete(marker);
            }, RebuildService.DeniedTimeoutSeconds);
            // Without POSIX delete, Windows keeps the name until the last handle of another program closes.
            while (File.Exists(marker) && limit.Elapsed.TotalSeconds < timeoutSeconds)
                UninterruptedLock.Finish(() => System.Threading.Thread.Sleep(25));
        }

        /// <summary>Remove a marker or a copy that nobody needs, on the way out with an earlier failure.</summary>
        internal static void Discard(string marker)
        {
            try { Delete(marker, MarkerDeleteTimeoutSeconds); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
        }

        /// <summary>
        /// <see cref="Discard"/> after the failed sync of the marker, which the disk can have all the same. Without a
        /// sync of the deletion, a power loss could bring it back beside files that have changed since.
        /// </summary>
        internal static void Retract(string marker)
        {
            Discard(marker);
            try { NativeFileSync.SyncDirectory(Path.GetDirectoryName(Path.GetFullPath(marker))); }
            catch (FileSyncException) { }
        }

        /// <summary>Whether a marker is there, or nobody can tell.</summary>
        internal static bool CanBeGuarded(string filename)
        {
            try { return FileHelper.ExistsOrThrow(GetMarkerFilename(filename)); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { return true; }
        }

        /// <summary>
        /// Make the last rename of a rebuild durable before the next one, so that a power loss keeps them in order.
        /// Storage that cannot sync a directory has no power-loss guarantee to keep (#2242): Direct and two-file
        /// Shared go on there, as they do when they sync the log's directory. Only the first sync of a rebuild may
        /// find that out and returns false; one that fails after it is <paramref name="required"/>, whatever it says.
        /// Windows has no such sync (see <see cref="NativeFileSync.SyncDirectory"/>).
        /// </summary>
        internal static bool Sync(string filename, bool required)
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(filename));
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    NativeFileSync.SyncDirectory(directory);
                    return true;
                }
                catch (FileSyncException error) when (!required && error.IsUnsupported) { return false; }
                // The process or the system has no free descriptor for the directory. Renames need none, so without
                // this wait a rebuild that rolled back completely would stay guarded after a short shortage.
                catch (FileSyncException error) when (error.IsOutOfDescriptors && elapsed.Elapsed < DescriptorTimeout) { }
                UninterruptedLock.Finish(() => System.Threading.Thread.Sleep(25));
            }
        }

        /// <summary><paramref name="finished"/>: the replacement is live, and the marker is a one-file recovery record.</summary>
        internal static void Complete(string filename, bool required, int timeoutSeconds = MarkerDeleteTimeoutSeconds, bool finished = false)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("before-recovery-marker-delete");
            RebuildService.SimulateInstallFailure?.Invoke("before-recovery-marker-delete");
#endif
            // Every rename is durable before the marker goes: a power loss leaves a complete database or a guarded one.
            Sync(filename, required);
            // Closing the new marker invites virus scanners and sync clients to open it, and on
            // Windows their handle fails the delete. Wait that out like the source rename does;
            // a marker that stays locked still fails here and keeps the database guarded.
            var marker = GetMarkerFilename(filename);
            try
            {
                if (finished) MappedRebuildRecovery.MarkFinished(marker, true, timeoutSeconds);
                Delete(marker, timeoutSeconds);
            }
            catch when (finished)
            {
                // The caller undoes the rebuild, or leaves the record to a recovery that restores the original.
                try { MappedRebuildRecovery.MarkFinished(marker, false, 0); }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { }
                throw;
            }
            try { Sync(filename, required); }
            catch (Exception error)
            {
                // The complete replacement names were synced before deletion.
                // Do not roll them back after losing the guard: a crash may
                // retain either the complete replacement or its recovery record.
                error.Data[MappedRebuildRecovery.RemovedMarkerKey] = true;
                throw;
            }
        }
    }
}
