using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// A log whose commits are nowhere else is never cut (#2785). These checks run before the open
    /// writes to either file, so a refused open changes nothing and can be repeated.
    /// </summary>
    internal partial class DiskService
    {
        // Journal recovery already compared the log with the data file, before it removed the footer.
        private bool _logGenerationChecked;

        private const string KEEP_LOG =
            "Neither file was changed. Keep both: opening the data file with this log would delete those transactions. ";

        private const string LOG_MOVED_BY_HAND =
            "Put the data file that belongs to this log back beside it. If this data file is the one you need, move the log " +
            "to a safe place, do not delete it, and open the data file without it.";

        /// <summary>
        /// Checks the log next to a checkpoint's footer or a conversion's records. Returns whether the log
        /// is the complete previous generation, so that its frames can go together with the footer.
        /// </summary>
        private bool RefuseForeignWal(HeaderJournal journal, byte[] header, bool published, Stream log, Stream data)
        {
            var page = new BufferSlice(header, 0, PAGE_SIZE);
            if (journal.Legacy)
            {
                // The data file is converted already. The conversion that left these records behind began
                // with an empty log, so commits beside them are those of another file.
                if (!published) return false;
                if (journal.IsConversionOf(page, log.Length)) return false;
                Reachability.Sometimes("refusal:foreign-wal");
                throw ForeignLog();
            }
            _logGenerationChecked = true;
            if (WalGeneration.ShareGeneration(header, journal.Header)) return false;
            var content = ForeignWal.Inspect(log, data, page, journal);
            if (content != ForeignWal.Content.MissingCommits) return content == ForeignWal.Content.Obsolete;
            Reachability.Sometimes("refusal:foreign-wal");
            throw ForeignLog();
        }

        private void RefuseForeignWal(BufferSlice header)
        {
            // The raw length: a 5.x log can be shorter than one frame.
            if (_logGenerationChecked || !this.HasRawLog()) return;
            var log = (ChecksummedWalStream)_logPool.Rent();
            try
            {
                var data = _dataPool.Rent();
                try
                {
                    if (ForeignWal.Inspect(log.RawStream, data, header, null) != ForeignWal.Content.MissingCommits) return;
                    Reachability.Sometimes("refusal:foreign-wal");
                    throw ForeignLog();
                }
                finally { _dataPool.Return(data); }
            }
            finally { _logPool.Return(log); }
        }

        /// <summary>
        /// The data file is missing or empty while its log has commits. A new database would delete them;
        /// a data file is synced before its log is created, so no crash leaves this behind.
        /// </summary>
        private void RefuseOrphanedWal()
        {
            if (!this.HasRawLog()) return;
            var log = (ChecksummedWalStream)_logPool.Rent();
            try
            {
                if (!ForeignWal.HoldsCommits(log.RawStream)) return;
                Reachability.Sometimes("refusal:orphaned-wal");
                throw new LiteException(LiteException.INVALID_DATABASE,
                    "Cannot create this database: its data file is missing or empty, but its log file holds committed " +
                    "transactions. A new database would delete them. The log was not changed. Put the data file that belongs " +
                    "to this log back beside it. To start with a new database, move the log to a safe place first.");
            }
            finally { _logPool.Return(log); }
        }

        private bool HasRawLog() => _logFactory.Exists() &&
            _logFactory.GetLength() + ((ChecksummedWalFactory)_logFactory).TrailingBytes >= PAGE_SIZE;

        private static LiteException ForeignLog() => new LiteException(LiteException.INVALID_DATABASE,
            "Cannot open this database: its log file holds committed transactions that do not belong to this data file " +
            "and are not in it. The log is from another database, or from another (older or newer) copy of this one. " +
            KEEP_LOG + LOG_MOVED_BY_HAND);
    }
}
