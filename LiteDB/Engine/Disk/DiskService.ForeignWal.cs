using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// A log with commits that are known to be nowhere else is not cut (#2785). These checks run before the
    /// open writes to either file, so a refused open can be repeated.
    /// </summary>
    internal partial class DiskService
    {
        // Journal recovery already compared the log with the data file, before it removed the footer.
        private bool _logGenerationChecked;

        /// <summary>
        /// The one place that decides what happens to such a log (D-44): the open fails and the user picks
        /// the files. The caller has not written anything and holds the only stream of the log.
        /// </summary>
        private LiteException KeepLog(string reason, string advice) => new LiteException(LiteException.INVALID_DATABASE,
            "Cannot open this database: {0} Opening it would delete the log file '{1}'. The log was not changed. {2}",
            reason, _logFactory.Name, advice);

        private const string PUT_BACK =
            "Keep both files. If the data file was deleted, replaced or restored without its log, put back the one that " +
            "belongs to this log. If you do not need these transactions, move the log to a safe place (do not delete it) " +
            "and open the database without it.";

        /// <summary>
        /// Checks the log next to a checkpoint's footer or a conversion's records. Returns whether the log
        /// is the complete previous generation, so that its frames can go together with the footer.
        /// </summary>
        private bool RefuseForeignWal(HeaderJournal journal, byte[] header, bool published, Stream log, Stream data)
        {
            var page = new BufferSlice(header, 0, PAGE_SIZE);
            if (!journal.Legacy)
            {
                _logGenerationChecked = true;
                return this.InspectWal(log, data, page, journal) == ForeignWal.Content.Obsolete;
            }
            // The conversion of this data file is complete. It began with an empty log, so commits beside
            // its records are those of another file.
            if (published && !journal.IsConversionOf(page, log.Length)) throw this.UnreadableForeignLog();
            return false;
        }

        private void RefuseForeignWal(BufferSlice header, Stream data)
        {
            if (_logGenerationChecked || !this.HasLogContent()) return;
            var log = (ChecksummedWalStream)_logPool.Rent();
            try { this.InspectWal(log.RawStream, data, header, null); }
            finally { _logPool.Return(log); }
        }

        private ForeignWal.Content InspectWal(Stream log, Stream data, BufferSlice header, HeaderJournal footer)
        {
            var content = ForeignWal.Inspect(log, data, header, footer, out var pageID);
            if (content == ForeignWal.Content.UnreadableCommits) throw this.UnreadableForeignLog();
            if (content != ForeignWal.Content.MissingCommits) return content;
            Reachability.Sometimes("refusal:foreign-wal");
            if (pageID != 0 && ForeignWal.IsDamaged(data, pageID))
                throw this.KeepLog($"page {pageID} of its data file is damaged, and the log holds another version of that " +
                    "page that can be the good one.",
                    "Keep both files. A copy of the data file alone, in another place, opens without the log and can be rebuilt.");
            throw this.KeepLog("its log holds committed transactions that are not in this data file " +
                $"(page {pageID} differs), and it does not continue this data file. The log is most likely from another " +
                "database, or from another (older or newer) copy of this one.", PUT_BACK);
        }

        /// <summary>
        /// The data file is missing, empty or cut off within its first page while its log has commits. A new
        /// database would delete them; a data file is synced before its log is created, so no crash leaves this behind.
        /// </summary>
        private void RefuseOrphanedWal()
        {
            if (!this.HasLogContent()) return;
            var log = (ChecksummedWalStream)_logPool.Rent();
            try
            {
                if (!ForeignWal.HoldsCommits(log.RawStream)) return;
                Reachability.Sometimes("refusal:orphaned-wal");
                throw this.KeepLog("its data file is missing, empty or cut off, but its log holds committed transactions.", PUT_BACK);
            }
            finally { _logPool.Return(log); }
        }

        // The length without frames as unit: a 5.x log can be shorter than one frame.
        private bool HasLogContent() => _logFactory.Exists() &&
            _logFactory.GetLength() + ((ChecksummedWalFactory)_logFactory).TrailingBytes >= PAGE_SIZE;

        private LiteException UnreadableForeignLog()
        {
            Reachability.Sometimes("refusal:foreign-wal");
            return this.KeepLog("its log does not belong to this data file. It holds the transactions of a LiteDB 5.x " +
                "database, or it is encrypted and this data file is not.", PUT_BACK);
        }
    }
}
