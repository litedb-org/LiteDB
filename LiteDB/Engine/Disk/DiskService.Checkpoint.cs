using System.Collections.Generic;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        internal void CheckpointStage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint(stage);
            _state.CheckpointStage?.Invoke(stage);
#endif
        }

#if DEBUG || TESTING
        internal int? DrainOverride => _state.CheckpointDrainMilliseconds;
        internal int? ReaderWaitOverride => _state.CheckpointReaderWait;
#endif

        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        internal void ReportCheckpoint(string outcome)
        {
#if DEBUG || TESTING
            _state.CheckpointOutcome?.Invoke(outcome);
#endif
        }

        // Recovered confirmations may exist only in the dead writer's OS cache.
        // Establish both the file and its name before quiet mapped publication.
        internal void SyncSharedRecovery()
        {
            _state.Validate();
            if (this.GetFileLength(FileOrigin.Log) == 0) return;
            var stream = this.WalWriter;
            using (UninterruptedLock.Enter(stream))
            {
                this.FlushLogToDisk(stream);
                if (!_logSyncProven || _logFlushDegraded || _logDirectoryUnsyncable || !_logDirectorySynced)
                    throw new IOException("Shared mapped recovery requires a verifiable WAL and directory sync.");
            }
        }

        internal void FlushLog()
        {
            if (this.GetFileLength(FileOrigin.Log) == 0) return;
            var stream = this.WalWriter;
            using (UninterruptedLock.Enter(stream)) SyncLogBarrier(stream);
        }

        /// <summary>
        /// The caller keeps the data and nobody keeps the log, so a close has to checkpoint, also with
        /// CHECKPOINT = 0: a commit that only the log has is gone with this engine.
        /// </summary>
        internal bool CommitsEndWithEngine => LogIsVolatile && _callerData && !_readOnly && !_readOnlyStorage;

        /// <summary>
        /// Without a log that outlives the engine nothing can repeat an interrupted copy: a disk that fills up
        /// after some pages were overwritten would leave a mix of old and new pages. Get the space for all
        /// pages first, so that a full disk fails the checkpoint while the data is still untouched.
        /// Data in memory or a temporary file of the engine itself is gone with it as well.
        /// </summary>
        internal void ReserveCheckpointSpace(IReadOnlyList<PagePosition> pages)
        {
            if (!this.CommitsEndWithEngine) return;
            // The header, at 0, is written by every checkpoint, whether it is among the pages or not.
            var positions = new long[pages.Count + 1];
            for (var i = 0; i < pages.Count; i++) positions[i] = BasePage.GetPagePosition(pages[i].PageID);
            var stream = _dataPool.Writer.Value;
            using (UninterruptedLock.Enter(stream))
            {
                if (stream is AesStream encrypted) encrypted.Reserve(positions);
                else if (stream is ConcurrentStream plain) plain.Reserve(positions);
            }
        }

        internal IEnumerable<PageBuffer> ReadCheckpointPages(IEnumerable<PagePosition> pages)
        {
            var stream = _logPool.Rent();
            try
            {
                var bytes = new byte[PAGE_SIZE];
                foreach (var page in pages)
                {
                    stream.Position = page.Position;
                    var offset = 0;
                    while (offset < bytes.Length)
                    {
                        var count = stream.Read(bytes, offset, bytes.Length - offset);
                        if (count == 0) throw new EndOfStreamException("Incomplete checkpoint WAL frame.");
                        offset += count;
                    }
                    var buffer = new PageBuffer(bytes, 0, 0)
                    {
                        Position = BasePage.GetPagePosition(page.PageID),
                        ShareCounter = 0
                    };
                    buffer.Write(uint.MaxValue, BasePage.P_TRANSACTION_ID);
                    buffer.Write(false, BasePage.P_IS_CONFIRMED);
                    yield return buffer;
                }
            }
            finally { _logPool.Return(stream); }
        }
    }
}
