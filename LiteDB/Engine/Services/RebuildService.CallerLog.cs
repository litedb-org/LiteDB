using System;
using System.IO;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    // A log that is a stream of the caller has no file that a rebuild could rename.
    internal partial class RebuildService
    {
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
        /// The open of the replacement overwrites the log. A log file is renamed before that; of a caller's stream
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
    }
}
