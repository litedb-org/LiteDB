using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// After a sync failed, the operating system may count the written bytes as clean though they never reached the
    /// device: a reopen still reads them from its cache, recovery accepts them, and a later sync succeeds without
    /// writing them. A power loss then takes every later commit behind them, though each was synced. Only the engine
    /// whose sync failed knows that it did and what it covered, so it writes those bytes again before it closes: the
    /// next sync, of whatever engine or process, covers them or fails too. Frames that an earlier sync confirmed are
    /// not touched, because a write that is cut off may damage what it overwrites.
    /// </summary>
    internal partial class DiskService
    {
        private const int REWRITE_CHUNK = 16 * PAGE_SIZE;

        // Protected by the WAL writer lock, except during single-threaded open. The last confirmation that a sync of
        // this engine covered, and the slots before it that were written since.
        private long _syncedConfirmation = -PAGE_SIZE;
        private HashSet<long> _unsyncedSlots = new HashSet<long>();

        // What the running grouped sync covers (its fields change under the WAL writer lock). The slots are null
        // when none runs.
        private long _groupConfirmation = -PAGE_SIZE;
        private HashSet<long> _groupSlots;

        // The device call of the grouped sync, which runs without the WAL writer lock; that it ended is pulsed.
        private readonly object _groupCall = new object();
        private volatile bool _groupCallRunning;

        // It succeeded with no other sync beside it.
        private volatile bool _groupSyncStoodAlone;

        private bool _dataHeaderUnproven;

#if DEBUG || TESTING
        /// <summary>Test hook: a failed sync writes this frame, or everything from it on (true), again.</summary>
        internal Action<long, bool> LogRewritten;

        /// <summary>Observer: a file, and the position and count of bytes that were written to it again.</summary>
        internal static Action<string, long, int> WrittenAgain;
#endif

        internal void SlotWritten(long position)
        {
            // Also a slot that the running grouped sync is about to confirm: it may not have seen this write.
            if (position <= (_groupSlots == null ? _syncedConfirmation : Math.Max(_syncedConfirmation, _groupConfirmation)))
                _unsyncedSlots.Add(position);
        }

        /// <summary>
        /// A sync by the log's writer succeeded. The system reports lost writes to one sync only: a grouped one that ran
        /// beside this one may get the failure, so its result decides about both. A checkpoint may not build on lost
        /// frames, so this waits for that result. The device call needs no lock, and it waits for blocks that this sync
        /// has waited for too, so it ends soon. A call that begins later takes nothing away.
        /// </summary>
        private void RequireNoFailureBesideSync()
        {
            if (_groupCallRunning)
                using (UninterruptedLock.Enter(_groupCall)) UninterruptedLock.WaitUntil(_groupCall, () => !_groupCallRunning);
            this.RequireNoLogSyncFailure();
        }

        /// <summary>A sync by the log's writer succeeded, and so did a grouped one beside it: they cover the whole log.</summary>
        internal void LogSynced()
        {
            _syncedConfirmation = _checksums.LastConfirmedPosition;
            _groupSlots?.Clear();
            _unsyncedSlots.Clear();
        }

        /// <summary>Whether a commit of the log may not have reached the device. Caller holds the log writer lock.</summary>
        private bool HasUnsyncedFrames => _groupSlots != null || _unsyncedSlots.Count != 0 || _syncedConfirmation < _checksums.LastConfirmedPosition;

        /// <summary>
        /// The grouped sync succeeded for certain, and its thread still waits for the log writer lock to say so.
        /// </summary>
        private void ConfirmGroupSync()
        {
            if (!_groupSyncStoodAlone || _groupSlots == null) return;
            _syncedConfirmation = Math.Max(_syncedConfirmation, _groupConfirmation);
            _groupSlots = null;
        }

        /// <summary>The log was cut: a grouped sync that is still running says nothing about what follows.</summary>
        internal void LogCut(long length)
        {
            if (_syncedConfirmation >= length) _syncedConfirmation = length - PAGE_SIZE;
            if (_groupConfirmation >= length) _groupConfirmation = length - PAGE_SIZE;
        }

        internal void GroupSyncStarts()
        {
            _groupConfirmation = _checksums.LastConfirmedPosition;
            _groupSyncStoodAlone = false;
            // Left over when a stop or a Dispose came between the capture and the sync.
            if (_groupSlots != null) _unsyncedSlots.UnionWith(_groupSlots);
            _groupSlots = _unsyncedSlots;
            _unsyncedSlots = new HashSet<long>();
        }

        /// <summary>
        /// The grouped sync ended, without a failure of any sync of the log (<paramref name="synced"/>) or not. Not
        /// synced and no failed sync: another failure stopped the engine first. Caller holds the log writer lock.
        /// </summary>
        internal void GroupSyncEnded(bool synced)
        {
            if (synced && !_logFlushDegraded) _groupSyncStoodAlone = true;
            this.ConfirmGroupSync();
            if (!synced && this.LogSyncFailed) this.RewriteUnsyncedLog();
            if (_groupSlots != null) _unsyncedSlots.UnionWith(_groupSlots);
            _groupSlots = null;
        }

        /// <summary>
        /// A sync of the log failed: write again what no sync of this engine covered. Best effort: the failure that is
        /// being reported comes first, and the engine stops in any case. Caller holds the log writer lock.
        /// </summary>
        internal void RewriteUnsyncedLog()
        {
            this.ConfirmGroupSync();
            try
            {
                // A grouped sync beside this one can have succeeded only because this one got the error.
                if (_groupSlots != null) _unsyncedSlots.UnionWith(_groupSlots);
                var log = ((ChecksummedWalStream)this.WalWriter).RawStream;
                var hidden = log is AesStream ? PAGE_SIZE : 0;
                var frame = ChecksumsEnabled ? WalChecksum.FrameSize : PAGE_SIZE;
                foreach (var position in _unsyncedSlots)
                {
                    var start = hidden + position / PAGE_SIZE * frame;
                    var written = Rewrite(log, start, start + frame);
#if DEBUG || TESTING
                    if (written) this.LogRewritten?.Invoke(position, false);
#endif
                }
                var synced = ChecksumsEnabled ? _syncedConfirmation / PAGE_SIZE + 1 : 0;
                var rest = Rewrite(log, synced == 0 ? 0 : hidden + synced * frame, long.MaxValue);
#if DEBUG || TESTING
                if (rest) this.LogRewritten?.Invoke(_syncedConfirmation + PAGE_SIZE, true);
#endif
            }
            catch (Exception ex)
            {
                LOG($"writing the log again after a failed sync failed too: {ex.Message}", "ERROR");
            }
        }

        /// <summary>
        /// Until its first checkpoint a data file is only the header that its creation wrote, and the log cannot
        /// restore that one. A process that ended before the sync of its creation leaves it in the cache only, and
        /// commits sync the log alone: the first engine after it syncs the data file too.
        /// </summary>
        private void ExpectUnsyncedHeader(HeaderPage header)
        {
            _dataHeaderUnproven = !_readOnly && !_readOnlyStorage && !LogIsVolatile && header.LastPageID == 0 &&
                !(_sharedDurability?.KnowsHeader(_checksums.HeaderSalt) ?? false);
        }

        /// <summary>Caller holds the log writer lock, or opens the engine.</summary>
        private void SyncCreatedHeader()
        {
            if (!_dataHeaderUnproven) return;
            var data = _dataPool.Writer.Value;
            try
            {
                using (UninterruptedLock.Enter(data)) this.SyncCreation(data);
            }
            catch (Exception ex)
            {
                // Without its header the database is lost, and every commit in the log with it.
                System.Threading.Interlocked.CompareExchange(ref _logSyncFailure, WriteFailure.InFile(ex, FileOrigin.Data), null);
                throw;
            }
            _dataHeaderUnproven = false;
            _sharedDurability?.KeepHeader(_checksums.HeaderSalt);
        }

        private void SyncCreation(Stream data)
        {
            try
            {
                data.FlushToDisk();
            }
            catch (Exception ex) when (_dataHeaderUnproven && IsDurableFlushUnsupported(ex))
            {
                data.Flush();
            }
            catch (Exception)
            {
                RewriteQuietly(data, 0, data is AesStream ? 2 * PAGE_SIZE : PAGE_SIZE);
                throw;
            }
        }

        /// <summary>
        /// A header that was written over the old one under its journal. The next open trusts a published header that it
        /// can read and removes the journal, so after a failed sync the header is written again. The other pages of a
        /// checkpoint are still in the log, and the next checkpoint writes them. RecoverHeaderJournal does the same for a
        /// process that was killed before it could. A log in memory goes with the engine: then nothing else has the pages,
        /// and the whole file is written again.
        /// </summary>
        private void SyncPublishedHeader(Stream data)
        {
            try
            {
                data.FlushToDisk();
            }
            catch (Exception)
            {
                var hidden = data is AesStream ? PAGE_SIZE : 0;
                if (LogIsVolatile) RewriteQuietly(data, 0, long.MaxValue);
                else RewriteQuietly(data, hidden, hidden + PAGE_SIZE);
                throw;
            }
        }

        /// <summary>
        /// A creation that ended after its hidden page: a header must not reach the device without the salt in it.
        /// </summary>
        private static void ResumeEncryptedCreation(Stream data)
        {
            if (data is AesStream && Rewrite(data, 0, PAGE_SIZE)) data.FlushToDisk();
        }

        /// <summary>
        /// Opening an encrypted data file syncs it when the hidden page was not complete before. When that fails, the
        /// page is written again, with the header behind it.
        /// </summary>
        internal static Stream OpenEncryptedData(string password, Stream stream) => new AesStream(password, stream,
            allowRecovery: false, syncFailed: () => RewriteQuietly(stream, 0, 2 * PAGE_SIZE));

        internal static void RewriteQuietly(Stream stream, long start, long end)
        {
            try { Rewrite(stream, start, end); }
            catch (Exception ex) { LOG($"writing a file again after a failed sync failed too: {ex.Message}", "ERROR"); }
        }

        /// <summary>
        /// Write the stored bytes from <paramref name="start"/> again, encrypted ones as they are.
        /// False for a stream that has no device behind it.
        /// </summary>
        private static bool Rewrite(Stream stream, long start, long end)
        {
            var stored = stream is AesStream encrypted ? encrypted.Stored : stream;
            if (stored is ConcurrentStream concurrent) stored = concurrent.Stored;
            if (!HasDevice(stored)) return false;
            using var callers = UninterruptedLock.Enter(stored);
            var before = stored.Position;
            var buffer = _bufferPool.Rent(REWRITE_CHUNK);
            try
            {
                end = Math.Min(end, stored.Length);
                while (start < end)
                {
                    stored.Position = start;
                    var count = stored.ReadFully(buffer, 0, (int)Math.Min(REWRITE_CHUNK, end - start));
                    if (count == 0) break;
                    stored.Position = start;
                    stored.Write(buffer, 0, count);
#if DEBUG || TESTING
                    if (stored is FileStream file) WrittenAgain?.Invoke(file.Name, start, count);
#endif
                    start += count;
                }
            }
            finally
            {
                _bufferPool.Return(buffer, true);
                stored.Position = before;
            }
            return true;
        }

        private static bool HasDevice(Stream stream) => stream is FileStream
#if DEBUG || TESTING
            || stream is IDurableStream
#endif
            ;
    }
}
