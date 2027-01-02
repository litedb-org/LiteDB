using System;
using System.IO;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    internal partial class RebuildService
    {
        /// <summary>
        /// The log file of the original moved away with it, but a caller's log stream stays and can still hold commits
        /// (CHECKPOINT = 0). The replacement has them, in a file of another generation: the next open would refuse that log
        /// (D-44). The original needs the log until the replacement is live and its name is on the device. A crash
        /// before the log is empty makes the next open refuse, and the data file alone is complete.
        /// </summary>
        private void EmptyCallerLog()
        {
            var log = _settings.LogStream;
            if (log == null || _settings.DataStream != null) return;
            try
            {
                if (log.Length == 0) return;
                try { NativeFileSync.SyncDirectory(Path.GetDirectoryName(Path.GetFullPath(_settings.Filename))); }
                // Storage that cannot sync at all keeps the order of writes only (#2242).
                catch (FileSyncException ex) when (ex.IsUnsupported) { }
                log.SetLength(0);
                try { log.FlushToDisk(); }
                catch (Exception ex) when (DiskService.IsDurableFlushUnsupported(ex)) { }
            }
            catch (Exception ex)
            {
                var error = new IOException("The database was rebuilt, but its LogStream could not be emptied. The data file has every " +
                    "commit: open it with an empty log stream. " + ex.Message, ex);
                error.Data[LiveStateDataKey] = LiveStateReplacement;
                throw error;
            }
        }
    }
}
