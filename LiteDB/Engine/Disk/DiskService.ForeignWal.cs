using System;
using System.Collections.Generic;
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
        /// What happens to such a log (D-44): the open fails and the user picks the files. Every refusal of D-44
        /// comes from here, before the open has written anything.
        /// </summary>
        private LiteException KeepLog(string reason, string advice = null, LiteException unread = null)
        {
            var stream = !((ChecksummedWalFactory)_logFactory).IsFile;
            var log = this.LogDisplayName;
            return new LiteException(unread?.ErrorCode ?? LiteException.INVALID_DATABASE, "Cannot open this database: {0} {1} The log was not changed. {2}", reason,
                // No open would delete it: it cannot be read, or the data file stops the open before that.
                unread != null ? "This is about " + log + "." :
                    (_readOnly ? "Opening it for writing" : "Opening it") + " would delete " + log + ".",
                advice ?? (stream ? "Keep both streams, and open the log with the data that belongs to it. If you do not need " +
                    "what is in the log, keep a copy of it and open the data with an empty log stream." : PUT_BACK) +
                    // The header of the data file was not compared with a log that cannot be read.
                    (unread != null ? " If that fails with a checksum error in the log, the data file also needs its own log." : ""));
        }

        // Streams of the caller have no file name.
        private string LogDisplayName => ((ChecksummedWalFactory)_logFactory).IsFile ? "the log file '" + _logFactory.Name + "'" :
            "the content of the log stream";

        private const string PUT_BACK =
            "Keep both files. If the data file was deleted, replaced or restored without its log, put back the one that " +
            "belongs to this log. If you do not need what is in the log, move it to a safe place (do not delete it) " +
            "and open the database without it.";

        /// <summary>
        /// Checks the log next to a checkpoint's footer or a conversion's records. Returns whether the log
        /// is the complete previous generation, so that its frames can go together with the footer.
        /// </summary>
        private bool RefuseForeignWal(HeaderJournal journal, byte[] header, byte[] primary, bool published, Stream log, Stream data)
        {
            var page = new BufferSlice(header, 0, PAGE_SIZE);
            if (!journal.Legacy)
            {
                _logGenerationChecked = true;
                return this.InspectWal(log, data, page, journal) == ForeignWal.Content.Obsolete;
            }
            // The conversion of this data file is complete. It began with an empty log, so commits beside
            // its records are those of another file.
            if (published ? !journal.IsConversionOf(page, log.Length) : journal.IsOfAnotherFile(primary, log)) throw this.UnreadableForeignLog(log);
            return false;
        }

        private void RefuseForeignWal(BufferSlice header, Stream data)
        {
            if (_logGenerationChecked || !this.HasLogContent()) return;
            var log = this.RentLogToCheck();
            try { this.InspectWal(log.RawStream, data, header, null); }
            finally { _logPool.Return(log); }
        }

        private ForeignWal.Content InspectWal(Stream log, Stream data, BufferSlice header, HeaderJournal footer)
        {
            var content = ForeignWal.Inspect(log, data, header, footer, out var pageID);
            // Recovery asks before it cuts something. The footer goes before that.
            if (content == ForeignWal.Content.Ordinary && footer != null)
                this.RefuseContinuedWal(log, ForeignWal.AcceptedSalts(header), ForeignWal.RetirementRoot(header));
            if (content != ForeignWal.Content.Ordinary && ForeignWal.RetirementRoot(header) != 0)
            {
                Reachability.Sometimes("refusal:foreign-wal");
                throw this.KeepLog("its data file continues in its own log, and this log is another or an older one.",
                    "Keep both files, and put the log that belongs to this data file back beside it. This data file cannot be " +
                    "opened without that log.", LiteException.InvalidDatabase());
            }
            if (content == ForeignWal.Content.UnreadableCommits) throw this.UnreadableForeignLog(log);
            if (content != ForeignWal.Content.MissingCommits) return content;
            Reachability.Sometimes("refusal:foreign-wal");
            if (pageID != 0 && ForeignWal.IsDamaged(data, pageID))
                throw this.KeepLog($"page {pageID} is damaged, blank or missing in its data file, and its log holds a " +
                    "committed version of that page. The data file is damaged or cut off, or the log is from another database " +
                    "or another copy of this one.",
                    "Keep a copy of both. If the data file was replaced or restored without its log, put back the one that " +
                    "belongs to this log. A copy of the data file alone, in another place, may open without the log and can then be " +
                    "rebuilt, but that loses what was on every damaged or missing page. In a file that was cut off, this can be everything.");
            throw this.KeepLog("its log holds committed transactions that are not in this data file " +
                $"(page {pageID} differs), and it does not continue this data file. The log is most likely from another " +
                "database, or from another (older or newer) copy of this one.");
        }

        // What the header said before the log's commits were applied to it.
        private List<byte[]> _openedSalts;
        private long _openedRoot;

        /// <summary>Called before recovery cuts the log, or reports it as damaged.</summary>
        internal void RefuseContinuedWal()
        {
            if (_openedSalts == null || !this.HasLogContent()) return;
            var log = this.RentLogToCheck();
            try { this.RefuseContinuedWal(log.RawStream, _openedSalts, _openedRoot); }
            finally { _logPool.Return(log); }
        }

        private void RefuseContinuedWal(Stream log, List<byte[]> salts, long root)
        {
            if (!ForeignWal.IsContinued(log, salts, root)) return;
            Reachability.Sometimes("refusal:foreign-wal");
            throw this.KeepLog("its data file is an older copy than its log. Checkpoints have moved commits of the log to a " +
                "newer data file, and this one does not have them.");
        }

        /// <summary>
        /// The data file is missing, empty or cut off within its first page while its log has commits. A new
        /// database would delete them; a data file is synced before its log gets frames, so no crash leaves this behind.
        /// </summary>
        private void RefuseOrphanedWal()
        {
            if (!this.HasLogContent()) return;
            var log = this.RentLogToCheck();
            try
            {
                if (!ForeignWal.HoldsCommits(log.RawStream)) return;
                Reachability.Sometimes("refusal:orphaned-wal");
                if (ForeignWal.IsDatabase(log.RawStream)) throw this.LogIsDatabase();
                throw this.KeepLog("its data file is missing, empty or cut off, but its log " + (ForeignWal.IsEncrypted(log.RawStream) ?
                    "is encrypted and can hold committed transactions." : "holds committed transactions."));
            }
            finally { _logPool.Return(log); }
        }

        // Raw bytes, not whole frames: a 5.x log can be shorter than one frame.
        private bool HasLogContent() => _logFactory.Exists() &&
            this.LogLengthToCheck() + ((ChecksummedWalFactory)_logFactory).TrailingBytes >= PAGE_SIZE;

        private LiteException LogIsDatabase() => this.KeepLog("its log is a database of its own.",
            ((ChecksummedWalFactory)_logFactory).IsFile ? "Close it if it is in use, and rename one of the two databases together with its own " +
            "log file, if it has one: LiteDB keeps the log of this one under that name." :
            "Open this data with a log stream of its own.");

        private LiteException UnreadableForeignLog(Stream log)
        {
            Reachability.Sometimes("refusal:foreign-wal");
            if (ForeignWal.IsDatabase(log)) return this.LogIsDatabase();
            return this.KeepLog("its log does not belong to this data file. It holds the transactions of a LiteDB 5.x " +
                "database or records of its conversion, or it is encrypted and this data file is not.");
        }

        // The log file that appeared where this engine was about to create its own.
        private LiteException _foreignLogFile;

        /// <summary>The first use of the log's writer: nothing is written to a log that was not there before.</summary>
        private Stream OpenWalWriter()
        {
            Stream writer;
            try { writer = UninterruptedLock.Finish(() => _writer.Value); }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.NOT_ENCRYPTED || ex.ErrorCode == LiteException.INVALID_PASSWORD ||
                ex.ErrorCode == LiteException.INVALID_DATABASE)
            {
                // An open reads no log without frames, so this one can also have been there before.
                throw new LiteException(ex.ErrorCode, "Cannot write to this database: {0} cannot be read with its password. It is " +
                    "not encrypted, encrypted with another password, or damaged, and writing would overwrite it. It was not changed. " +
                    "Close the database, move that log away, and open the database again.", this.LogDisplayName);
            }
            // Another thread cannot write before this one looked.
            using (UninterruptedLock.Enter(_walWriterCheck))
            {
                if (_walWriterOpened) return writer;
                this.LookForForeignLog(writer);
                _walWriterOpened = true;
            }
            return writer;
        }

        /// <summary>
        /// An engine that owns the database alone found no log or an empty one when it was opened, or its checkpoint emptied
        /// the log: what is there now was put there since, for example by a database that has the name of the log, and
        /// would be overwritten. The caller holds the writer, or is the only one that has it.
        /// </summary>
        private void LookForForeignLog(Stream writer)
        {
            if (_foreignLogFile != null || !this.OwnsEmptyLogFile || ((ChecksummedWalStream)writer).RawStream.Length < PAGE_SIZE) return;
            Reachability.Sometimes("refusal:foreign-wal");
            _foreignLogFile = this.ForeignLogFile("write to");
        }

        /// <summary>Before the first bytes go into an empty log. The caller holds the writer.</summary>
        private void RequireOwnEmptyLog(Stream writer)
        {
            this.LookForForeignLog(writer);
            if (_foreignLogFile != null) throw _foreignLogFile;
        }

        /// <summary>A rebuild moves the log at the path away. The caller has the database exclusively.</summary>
        internal void RefuseForeignLogFile()
        {
            if (!this.OwnsEmptyLogFile || !this.HasLogContent()) return;
            Reachability.Sometimes("refusal:foreign-wal");
            throw this.ForeignLogFile("rebuild");
        }

        private bool OwnsEmptyLogFile => !_sharedMode && ((ChecksummedWalFactory)_logFactory).IsFile &&
            _logLength == -PAGE_SIZE && _checksums.JournalBytes == 0;

        private LiteException ForeignLogFile(string what) => new LiteException(LiteException.INVALID_DATABASE, "Cannot {0} this database: {1} " +
            "was put beside it while it was open, and " + (what == "rebuild" ? "a rebuild would move that file away" :
            "writing would overwrite that file") + ". It was not changed. " +
            "Close the database, move that log file away, and open the database again.", what, this.LogDisplayName);

        private readonly object _walWriterCheck = new object();
        private volatile bool _walWriterOpened;

        private ChecksummedWalStream RentLogToCheck() => this.NameUnreadLog(() => (ChecksummedWalStream)_logPool.Rent());

        // The length of a short encrypted log depends on what it holds.
        private long LogLengthToCheck() => this.NameUnreadLog(_logFactory.GetLength);

        private T NameUnreadLog<T>(Func<T> read)
        {
            try { return read(); }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.NOT_ENCRYPTED)
            {
                throw this.KeepLog("its log is not encrypted, or its first page is damaged, but " +
                    "the database is opened with a password.", unread: ex);
            }
            // The password already opened the data file, if there is one.
            catch (LiteException ex) when (ex.ErrorCode == LiteException.INVALID_PASSWORD || ex.ErrorCode == LiteException.INVALID_DATABASE)
            {
                throw this.KeepLog("its log cannot be opened with this password: it is encrypted with another one, " +
                    "or its first page is damaged.", unread: ex);
            }
        }
    }
}
