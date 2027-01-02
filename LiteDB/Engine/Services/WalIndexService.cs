using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Do all WAL index services based on LOG file - has only single instance per engine
    /// [Singleton - ThreadSafe]
    /// </summary>
    internal partial class WalIndexService
    {
        private const int READER_WAIT_MILLISECONDS = 10;
        private const int NO_WAIT_MILLISECONDS = 0;

        private readonly DiskService _disk;
        private readonly LockService _locker;
        private readonly CheckpointBackoff _backoff;
        // Shared engines close after each operation; their close checkpoints follow
        // the back-off that outlives the engine instead of running unconditionally.
        private readonly bool _rationClose;

        private readonly Dictionary<uint, List<KeyValuePair<int, long>>> _index = new Dictionary<uint, List<KeyValuePair<int, long>>>();
        private readonly ReadWriteLock _indexLock = new ReadWriteLock();

        private readonly HashSet<uint> _confirmTransactions = new HashSet<uint>();
        private readonly Func<object> _getCommitLock;
        private readonly ICoordinationSignals _signals;

        private int _currentReadVersion = 0;

        /// <summary>
        /// Store last used transaction ID
        /// </summary>
        private int _lastTransactionID = 0;

        public WalIndexService(DiskService disk, LockService locker, Func<int[]> sharedReaders = null, Func<object> getCommitLock = null,
            CheckpointBackoff backoff = null, ICoordinationSignals signals = null)
        {
            _disk = disk;
            _signals = signals;
            _locker = locker;
            _sharedReaders = sharedReaders;
            _backoff = backoff ?? new CheckpointBackoff();
            _rationClose = backoff != null;
            // Recovery and legacy migration can replace the header during open.
            // Resolve the same header monitor used by the resulting transactions.
            _getCommitLock = getCommitLock ?? (() => this);
            this.TransactionIDSource = this.NextTransactionID;
        }

        /// <summary>
        /// <see cref="NextTransactionID"/> as one delegate for every write of this engine
        /// </summary>
        internal Func<uint> TransactionIDSource { get; }

        /// <summary>
        /// Get current read version for all new transactions
        /// </summary>
        public int CurrentReadVersion
        {
            get
            {
                using (UninterruptedLock.EnterRead(_indexLock))
                {
                    return Math.Min(_currentReadVersion, _disk.CommitReadVersionLimit);
                }
            }
        }

        /// <summary>
        /// Get current counter for transaction ID
        /// </summary>
        public int LastTransactionID => _lastTransactionID;

        /// <summary>
        /// Clear WAL index links and cache memory. Used after checkpoint and rebuild rollback
        /// </summary>
        public void Clear()
        {
            using var truncate = (_signals as IWriteAdmissionSignals)?.TryEnterTruncate();
            if (_signals is IWriteAdmissionSignals && truncate == null)
                throw new InvalidOperationException("WAL truncation requires the only Shared participant.");
            _signals?.StructuralBegin();
            var index = UninterruptedLock.EnterWrite(_indexLock);

            try
            {
                // reset 
                _confirmationPositions.Clear();
                _confirmTransactions.Clear();
                _index.Clear();

                _lastTransactionID = 0;
                _currentReadVersion = 0;
                _backfillVersion = 0;

                // clear cache
                _disk.ClearSchemaCache();
                _disk.Cache.Clear();

                // Invalidate the old generation only after checkpoint synced data.
                _disk.RotateWalSalt();
                // clear log file (sync)
                _disk.SetLength(0, FileOrigin.Log);
            }
            finally
            {
                index.Dispose();
                _signals?.StructuralEnd(0);
            }
        }

        /// <summary>
        /// Get new transactionID in thread safe way
        /// </summary>
        public uint NextTransactionID()
        {
            return (uint)Interlocked.Increment(ref _lastTransactionID);
        }

        /// <summary>The pages that have any version in the log.</summary>
        internal uint[] GetPageIDs()
        {
            using (UninterruptedLock.EnterRead(_indexLock)) return _index.Keys.ToArray();
        }

        /// <summary>
        /// Checks if a Page/Version are in WAL-index memory. Consider version that are below parameter. Returns PagePosition of this page inside WAL-file or Empty if page doesn't found.
        /// </summary>
        public long GetPageIndex(uint pageID, int version, out int walVersion)
        {
            // wal-index versions must be greater than 0 (version 0 is datafile)
            if (version == 0)
            {
                walVersion = 0;
                return long.MaxValue;
            }

            // to get page position, enter _index in read mode
            using (UninterruptedLock.EnterRead(_indexLock))
            {
                // get page slot in cache
                if (_index.TryGetValue(pageID, out var list))
                {
                    // list are sorted by version number
                    var idx = list.Count;
                    var position = long.MaxValue;

                    walVersion = version;

                    // get all page versions in wal-index
                    // and then filter only equals-or-less then selected version
                    while (idx > 0)
                    {
                        idx--;

                        var v = list[idx];

                        if (v.Key <= version)
                        {
                            walVersion = v.Key;

                            position = v.Value;
                            break;
                        }
                    }

                    return position;
                }

                walVersion = int.MaxValue;

                return long.MaxValue;
            }
        }

        /// <summary>
        /// Add transactionID in confirmed list and update WAL index with all pages positions
        /// </summary>
        public void ConfirmTransaction(uint transactionID, PageTable<PagePosition> pagePositions, long headerPosition = long.MaxValue)
        {
            int visible;
            // must lock commit operation to update WAL-Index (memory only operation)
            using (UninterruptedLock.EnterWrite(_indexLock))
            {
                // Confirmation frames always append. Their physical sequence is
                // stable even after obsolete transactions are removed from the WAL.
                var confirmation = headerPosition == long.MaxValue ? LastPosition(pagePositions) : headerPosition;
                _currentReadVersion = checked((int)(confirmation / PAGE_SIZE + 1));
                _confirmationPositions[_currentReadVersion] = confirmation;
                _confirmTransactions.Add(transactionID);

                // update wal-index
                foreach (var pos in pagePositions.Values) this.AddPageVersion(pos);
                if (headerPosition != long.MaxValue) this.AddPageVersion(new PagePosition(0, headerPosition));
                visible = _currentReadVersion;
            }
            // A grouped writer has only appended the confirmation here. Its
            // publication is deferred until TransactionService has waited for the
            // covering durable ticket.  Non-grouped writes have already crossed
            // their synchronous flush in WriteLogDisk.
            if (_disk.CommitGroup == null)
            {
                if (_signals is IWriteAdmissionSignals) _disk.PublishCompletedCommit(visible);
                else _signals?.Committed(visible);
            }
        }

        // Add the current version/position into pageID slot. The caller holds the index write lock.
        private void AddPageVersion(PagePosition page)
        {
            if (_index.TryGetValue(page.PageID, out var slot) == false)
            {
                slot = new List<KeyValuePair<int, long>>();

                _index.Add(page.PageID, slot);
            }

            slot.Add(new KeyValuePair<int, long>(_currentReadVersion, page.Position));
        }

        private static long LastPosition(PageTable<PagePosition> pages)
        {
            ENSURE(pages.Count > 0, "a confirmed transaction must have written a page");
            var last = long.MinValue;
            foreach (var page in pages.Values) last = Math.Max(last, page.Position);
            return last;
        }

        /// <summary>
        /// Load all confirmed transactions from log file (used only when open datafile)
        /// Don't need lock because it's called on ctor of LiteEngine
        /// </summary>
        public void RestoreIndex(ref HeaderPage header, Action<HeaderPage> validateHeader = null)
        {
            // get all page positions
            var positions = new Dictionary<long, List<PagePosition>>();


            var recovery = new WalRecovery();
            var pages = _disk.ReadFull(FileOrigin.Log);
            if (_disk.ChecksumsEnabled) pages = recovery.Read(pages);
            var legacyLimit = _disk.ChecksumsEnabled ? uint.MaxValue : this.LegacyPageLimit(header);
            var legacy = !_disk.ChecksumsEnabled;
            // A 5.x header keeps the creation time it was created with: a committed header with
            // another one is another database's.
            var legacyCreation = legacy ? header.Buffer.ReadInt64(HeaderPage.P_CREATION_TIME) : 0L;
            foreach (var buffer in pages)
            {
                var current = buffer.Position;
                var blank = buffer.IsBlank();
                // A blank-slot test sees only the first 16 bytes, before the format marker.
                // Check abandoned and apparently blank marked pages before any bookkeeping.
                if (legacy && (!blank || buffer.ReadByte(BasePage.P_PAGE_FORMAT) != PageChecksum.Legacy))
                {
                    DiskService.EnsureLegacyWalPageFormat(buffer, current);
                    // The drain appends its header journal to this log. When it was interrupted and 5.x then
                    // appended commits, that journal is no longer the footer, and none of it is redo.
                    if (HeaderJournal.IsDrainDescriptor(buffer, current)) continue;
                    if (!IsLegacyPage(buffer, buffer.ReadUInt32(BasePage.P_PAGE_ID)))
                        throw LegacyPageInvalid(buffer.ReadUInt32(BasePage.P_PAGE_ID));
                }
                if (blank)
                {
                    // Durably cleared slots can be reused by later unconfirmed frames.
                    _disk.RegisterFreeLogPosition(current);
                    continue;
                }

                // read direct from buffer to avoid create BasePage structure
                var pageID = buffer.ReadUInt32(BasePage.P_PAGE_ID);
                if (!buffer.WalFrame.Retired) _disk.RecordLogPosition(pageID, current);
                var isConfirmed = buffer.ReadBool(BasePage.P_IS_CONFIRMED);
                var transactionID = buffer.ReadUInt32(BasePage.P_TRANSACTION_ID);
                // No engine gets this far, and the conversion needs a free ID after the highest one
                if (legacy && transactionID == uint.MaxValue) ENSURE(false, "log page {0} has an impossible transaction ID", current / PAGE_SIZE);
                _disk.RecordLogTransactionID(transactionID);

                var position = new PagePosition(pageID, current);

                if (!positions.TryGetValue(transactionID, out var list))
                    positions[transactionID] = list = new List<PagePosition>();
                if (!buffer.WalFrame.Retired) list.Add(position);

                if (isConfirmed)
                {
                    // Retired confirmation payloads are not live header/page images.
                    // Their witnesses still confirm the surviving frames at the same
                    // stable physical version as before reclamation.
                    var version = checked((int)(current / PAGE_SIZE + 1));
                    if (legacy)
                    {
                        // A 5.x commit that allocated pages confirms with its header, whose LastPageID
                        // counts every ID handed out so far, also to transactions still open whose
                        // pages never reached the WAL (concurrent writers).
                        if (pageID == 0)
                        {
                            if (buffer.ReadInt64(HeaderPage.P_CREATION_TIME) != legacyCreation) throw LegacyForeignLog();
                            legacyLimit = Math.Max(legacyLimit, buffer.ReadUInt32(HeaderPage.P_LAST_PAGE_ID));
                        }
                        foreach (var entry in list)
                            if (entry.PageID > legacyLimit) throw LegacyPageOutOfRange(entry.PageID, legacyLimit);
                    }
                    _confirmTransactions.Add(transactionID);
                    _currentReadVersion = version;
                    if (!buffer.WalFrame.Retired) _confirmationPositions[version] = current;
                    foreach (var entry in list)
                    {
                        if (!_index.TryGetValue(entry.PageID, out var versions))
                            _index[entry.PageID] = versions = new List<KeyValuePair<int, long>>();
                        // A damaged or reused transaction ID can put an old page into a later commit
                        if (legacy && versions.Count > 0 && versions[versions.Count - 1].Value > entry.Position) continue;
                        versions.Add(new KeyValuePair<int, long>(version, entry.Position));
                    }
                    positions.Remove(transactionID);

                    var pageType = (PageType)buffer.ReadByte(BasePage.P_PAGE_TYPE);

                    // when a header is modified in transaction, must always be the last page inside log file (per transaction)
                    if (pageType == PageType.Header && !buffer.WalFrame.Retired) CopyConfirmedHeader(ref header, buffer);
                }

                // Keep the greatest observed ID, including abandoned transactions.
                // Reusing one would make its old pages appear committed.
                if (transactionID > unchecked((uint)_lastTransactionID))
                {
                    _lastTransactionID = unchecked((int)transactionID);
                }

            }
            if (_disk.ChecksumsEnabled)
            {
                validateHeader?.Invoke(header);
                _disk.FinishWalRecovery(recovery);
                this.RecordScan(recovery, positions.Values);
                var occupied = new HashSet<long>(_index.Values.SelectMany(x => x).Select(x => x.Value));
                foreach (var position in _disk.Retirement.Slots.Keys)
                    if (!occupied.Contains(position)) _disk.RegisterFreeLogPosition(position);
            }
        }


        /// <summary>
        /// Legacy WAL pages carry no checksum: a torn or foreign page can name any page ID, and the
        /// drain would write it that far into the data file. A committed page is an existing page,
        /// one a transaction in this WAL allocated (each of which the WAL holds), or one below the
        /// LastPageID of a committed header in the WAL (raised while reading it).
        /// </summary>
        private uint LegacyPageLimit(HeaderPage header)
        {
            var dataPages = _disk.GetFileLength(FileOrigin.Data) / PAGE_SIZE;
            var logPages = _disk.GetFileLength(FileOrigin.Log) / PAGE_SIZE;
            return (uint)Math.Min(uint.MaxValue, Math.Max(header.LastPageID, dataPages - 1) + logPages);
        }

        /// <summary>Page 0 is the header and only the header: any other combination, or an unknown type, is not a page.</summary>
        private static bool IsLegacyPage(PageBuffer buffer, uint pageID)
        {
            var type = buffer.ReadByte(BasePage.P_PAGE_TYPE);
            return type <= (byte)PageType.Schema && (pageID == 0) == (type == (byte)PageType.Header);
        }

        private static LiteException LegacyPageInvalid(uint pageID) => new LiteException(LiteException.INVALID_DATABASE,
            "Cannot open this database: its log file holds a page (ID {0}) that is not a valid page of its type, so " +
            "the log is damaged or belongs to another data file. Replaying it could overwrite the data file with it. " +
            KEEP_BOTH_FILES + "LiteDB 5.0.21 may still read them: open and close copies of both files with it, check their data " +
            "and open the copies here.", pageID);

        // Moving the log away and going on without it would drop the commits only the log holds.
        private const string KEEP_BOTH_FILES =
            "Nothing was changed. Keep both files: the log can hold committed transactions that the data file does not have. ";

        /// <summary>
        /// A rebuild reads every committed page of a 5.x log. Before an automatic one, refuse a log that commits the header
        /// of another database. The other pages that <see cref="RestoreIndex"/> refuses can also be damage of the own
        /// log, for which a rebuild is; it keeps both files as a backup.
        /// </summary>
        internal static void RefuseForeignLegacyLog(DiskService disk, HeaderPage header)
        {
            if (disk.ChecksumsEnabled) return;
            var created = header.Buffer.ReadInt64(HeaderPage.P_CREATION_TIME);
            // A damaged time proves nothing, as in the reader of the rebuild.
            if (created <= 0 || created > DateTime.MaxValue.Ticks) return;
            foreach (var page in disk.ReadFull(FileOrigin.Log))
                if (!page.IsBlank() && !HeaderJournal.IsDrainDescriptor(page, page.Position) && page.ReadUInt32(BasePage.P_PAGE_ID) == 0 &&
                    page.ReadByte(BasePage.P_PAGE_TYPE) == (byte)PageType.Header && page.ReadBool(BasePage.P_IS_CONFIRMED) &&
                    page.ReadInt64(HeaderPage.P_CREATION_TIME) != created) throw LegacyForeignLog();
        }

        internal static LiteException LegacyForeignLog() => new LiteException(LiteException.INVALID_DATABASE,
            "Cannot open this database: its log file commits the header of another database (created at another " +
            "time), so the log belongs to another data file. Replaying it would overwrite the data file with that " +
            "database's pages, and so would LiteDB 5.0.21. " + KEEP_BOTH_FILES + "Put the data file that belongs to this log " +
            "back beside it. If this data file is the one you need, move the log to a safe place, do not delete it, and " +
            "put this data file's own log back, if it had one.");

        private static LiteException LegacyPageOutOfRange(uint pageID, uint limit) => new LiteException(LiteException.INVALID_DATABASE,
            "Cannot open this database: its log file holds a committed page (ID {0}) beyond any page the data and log " +
            "files can hold (up to {1}), so the log is damaged or belongs to another data file. Replaying it would write " +
            "that page far past the end of the data file, and so would LiteDB 5.0.21. " + KEEP_BOTH_FILES +
            "Restore a data file and its log that were copied together. A copy of the data file alone, in another " +
            "place, opens without the transactions in the log.", pageID, limit);

        private static void CopyConfirmedHeader(ref HeaderPage header, PageBuffer buffer)
        {
            // page buffer instance can't change
            var headerBuffer = header.Buffer;
            var fileVersion = header.FileVersion;

            // copy this buffer block into original header block
            Buffer.BlockCopy(buffer.Array, buffer.Offset, headerBuffer.Array, headerBuffer.Offset, PAGE_SIZE);

            // re-load header (using new buffer data)
            header = new HeaderPage(headerBuffer);
            header.EnsureVersion(fileVersion);
            header.TransactionID = uint.MaxValue;
            header.IsConfirmed = false;
        }
    }
}
