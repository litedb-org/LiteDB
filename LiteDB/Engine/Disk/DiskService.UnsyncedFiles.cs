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
    /// whose sync failed knows that it did and what it covered, so it writes those bytes again before it stops: the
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

        // What the running grouped sync covers, or null (these fields change under the WAL writer lock).
        private long _groupConfirmation = -PAGE_SIZE;
        private HashSet<long> _groupSlots;
        private long _groupBase; // _syncedConfirmation when it began

        // The device call of the grouped sync, which runs without the WAL writer lock. The system reports an error to one
        // sync only: another one beside it, or right after it, can succeed without the frames that were lost.
        private enum GroupSync { Captured, Running, Synced, Failed }
        private volatile GroupSync _groupSync;
        private readonly object _groupCall = new object(); // pulsed when that call ended

        /// <summary>
        /// A sync of the log failed. A closing engine is not stopped by it, but the frames of a commit whose own sync
        /// succeeded beside it can be the ones that were lost. Changes under the WAL writer lock.
        /// </summary>
        internal bool LogSyncFailed { get; private set; }

        private bool _dataHeaderUnproven;

#if DEBUG || TESTING
        /// <summary>Observer: a file, and the position and count of bytes that were written to it again.</summary>
        internal static Action<string, long, int> WrittenAgain;
#endif

        private void SlotWritten(long position)
        {
            // The running grouped sync does not cover it, and its end moves the confirmation over it.
            if (position <= _syncedConfirmation || (_groupSlots != null && position <= _groupConfirmation)) _unsyncedSlots.Add(position);
        }

        /// <summary>A sync of the log succeeded.</summary>
        private void LogSynced()
        {
            if (_groupSlots != null)
            {
                // Its result says whether this success holds, and a checkpoint may not build on lost frames. The call
                // needs no lock, and it waits for blocks that this sync has waited for too, so it ends soon.
                if (_groupSync == GroupSync.Running)
                    using (UninterruptedLock.Enter(_groupCall)) UninterruptedLock.WaitUntil(_groupCall, () => _groupSync != GroupSync.Running);
                var group = _groupSync;
                if (group == GroupSync.Failed) throw new IOException("The device sync of a commit that ran beside this one failed.");
                if (group == GroupSync.Synced) _groupSlots = null;
                else
                {
                    // Captured: this sync covered its frames, but its call can still take the error of later ones.
                    _groupSlots.Clear();
                    _groupBase = _checksums.LastConfirmedPosition;
                }
            }
            _syncedConfirmation = _checksums.LastConfirmedPosition;
            _unsyncedSlots.Clear();
        }

        /// <summary>The log was cut: a grouped sync that is still running says nothing about what follows the cut.</summary>
        private void LogCut(long length)
        {
            if (_syncedConfirmation >= length) _syncedConfirmation = length - PAGE_SIZE;
            if (_groupConfirmation >= length) _groupConfirmation = length - PAGE_SIZE;
            if (_groupBase >= length) _groupBase = length - PAGE_SIZE;
        }

        private void GroupSyncStarts()
        {
            _groupConfirmation = _checksums.LastConfirmedPosition;
            _groupSlots = _unsyncedSlots;
            _groupBase = _syncedConfirmation;
            _groupSync = GroupSync.Captured;
            _unsyncedSlots = new HashSet<long>();
        }

        private void SyncGroup(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path)
        {
            var result = GroupSync.Failed;
            _groupSync = GroupSync.Running;
            try
            {
                NativeFileSync.FlushDevice(handle, path);
                _logSyncProven = true;
                result = GroupSync.Synced;
            }
            catch (Exception error) when (IsDurableFlushUnsupported(error))
            {
                MarkLogFlushDegraded(error);
                result = GroupSync.Synced;
            }
            finally
            {
                using (UninterruptedLock.Enter(_groupCall))
                {
                    _groupSync = result;
                    System.Threading.Monitor.PulseAll(_groupCall);
                }
            }
        }

        /// <summary>
        /// The grouped sync ended, or what follows it failed: then its frames are safe all the same.
        /// Caller holds the log writer lock.
        /// </summary>
        internal void GroupSyncEnded()
        {
            if (_groupSync == GroupSync.Failed)
            {
                if (_groupSlots != null) _syncedConfirmation = Math.Min(_syncedConfirmation, _groupBase);
                this.RewriteUnsyncedLog();
            }
            // Null: another sync has covered the same frames since.
            else if (_groupSlots != null) _syncedConfirmation = Math.Max(_syncedConfirmation, _groupConfirmation);
            _groupSlots = null;
        }

        /// <summary>
        /// A sync of the log failed: write again what no sync of this engine covered. Best effort: the failure that is
        /// being reported comes first, and the engine stops in any case. Caller holds the log writer lock.
        /// </summary>
        private void RewriteUnsyncedLog()
        {
            this.LogSyncFailed = true;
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
                    Rewrite(log, start, start + frame);
                }
                var synced = ChecksumsEnabled ? _syncedConfirmation / PAGE_SIZE + 1 : 0;
                Rewrite(log, synced == 0 ? 0 : hidden + synced * frame, long.MaxValue);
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
            using (UninterruptedLock.Enter(data)) this.SyncCreation(data);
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
