using System;
using System.IO;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    // A log that is a stream of the caller has no file that a rebuild could rename.
    internal partial class RebuildService
    {
        /// <summary>
        /// Exception.Data key, a text: the replacement is live, but the caller's log stream is not known to be empty. The
        /// engine must stay closed: new commits would go to a stream that failed, and the caller is told to drop it.
        /// </summary>
        internal const string CallerLogErrorDataKey = "LiteDB.Rebuild.LogStreamError";

        /// <summary>
        /// A rebuild moves the log file away, or a later open would replay it over the replacement. When the caller's
        /// LogStream is on that file, it follows the moved file on Unix, and the next open misses what is committed to
        /// it from then on. A wrapped stream does not tell its file, so any file at that name refuses the rebuild.
        /// </summary>
        internal static void RequireFreeLogName(EngineSettings settings)
        {
            var log = FileHelper.GetLogFile(settings.Filename);
            if (settings.LogStream == null || !FileHelper.ExistsOrThrow(log)) return;
            throw new InvalidOperationException($"Rebuild needs the name '{log}', but a file is there although this database " +
                "has a LogStream, and no file was changed. If the stream is on that file, open the database without a LogStream " +
                "to rebuild or upgrade it. Otherwise move the file away, and keep the stream: it can hold commits.");
        }

        /// <summary>
        /// Rebuild refuses read-only storage, but an open with AutoRebuild or Upgrade comes here too. A log that cannot be
        /// emptied would refuse every open of the replacement.
        /// </summary>
        private void RequireWritableCallerLog()
        {
            if (_settings.LogStream == null || _settings.LogStream.CanWrite || _settings.SharedLogIsEmpty()) return;
            throw new IOException("The data file must be rebuilt, but the LogStream of this database holds commits and cannot be written, " +
                "and no file was changed. Open the database with a writable copy of the stream.");
        }

        /// <summary>
        /// The log is emptied after the installation. A log file is renamed before that; of a caller's stream
        /// only this copy keeps the commits that the rebuild could not read.
        /// </summary>
        private string BackupCallerLog()
        {
            if (_settings.LogStream == null || _settings.SharedLogIsEmpty()) return null;
            var filename = FileHelper.GetSuffixFile(FileHelper.GetLogFile(_settings.Filename), "-backup", true);
            try
            {
                LiteDB.Client.Shared.DatabaseFileRights.Create(filename, _settings.Filename);
                using (var backup = new FileStream(filename, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    _settings.LogStream.Position = 0;
                    _settings.LogStream.CopyTo(backup);
                    backup.FlushToDisk();
                }
                return filename;
            }
            catch
            {
                RebuildRecovery.Discard(filename);
                throw;
            }
        }

        /// <summary>The installation failed: what happens to a caller's log depends on which database is live now.</summary>
        private void SettleCallerLog(string copy, Exception error)
        {
            // A marker that stayed names the copy and keeps the engine closed: the stream is not used any more.
            if (RebuildRecovery.CanBeGuarded(_settings.Filename)) return;
            var live = error.Data[LiveStateDataKey] as string ?? LiveStateOriginal;
            var undo = error.Data.Contains(RollbackErrorsDataKey);
            if (live == LiveStateOriginal)
            {
                // After a failed undo step, such as its last sync, the marker can come back.
                if (copy != null && !undo) RebuildRecovery.Discard(copy);
            }
            else if (live == LiveStateReplacement)
            {
                try
                {
                    // After a failed sync in the undo a power loss can still undo renames: keep both.
                    if (!undo || (error.Data[RollbackErrorsDataKey] is Exception errors && !NativeFileSync.IsFailedSync(errors))) this.EmptyCallerLog();
                    else if (!_settings.SharedLogIsEmpty())
                        error.Data[CallerLogErrorDataKey] = "The LogStream keeps the commits of the original, because a sync failed in the undo.";
                }
                catch (Exception emptying)
                {
                    error.Attach(RollbackErrorsDataKey, new AggregateException(emptying));
                    error.Data[CallerLogErrorDataKey] = emptying.Message;
                }
            }
        }

        /// <summary>
        /// The log file of the original moved away with it, but a caller's log stream stays and can still hold commits
        /// (CHECKPOINT = 0). The replacement has them, in a file of another generation: the next open would refuse that log
        /// (D-44). The original needs the log until the replacement is live; from then on <see cref="BackupCallerLog"/>
        /// keeps it, also when a power loss brings the marker back. A crash before the log is empty makes the next open
        /// refuse, and the data file alone is complete.
        /// </summary>
        private void EmptyCallerLog()
        {
            var log = _settings.LogStream;
            if (log == null || _settings.DataStream != null) return;
            try
            {
                // One that cannot be written has no commits: RequireWritableCallerLog.
                if (!log.CanWrite || log.Length == 0) return;
                log.SetLength(0);
                try { log.FlushToDisk(); }
                catch (Exception ex) when (DiskService.IsDurableFlushUnsupported(ex)) { }
            }
            catch (Exception ex)
            {
                var error = new IOException("The database was rebuilt, but its LogStream could not be emptied. The data file has every " +
                    "commit that could be read, and the '-log-backup' file keeps the log: open the database with an empty log stream. " + ex.Message, ex);
                error.Data[LiveStateDataKey] = LiveStateReplacement;
                error.Data[CallerLogErrorDataKey] = error.Message;
                throw error;
            }
        }
    }
}
