using System.Collections.Generic;
using System.IO;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        private WalCommitGroup _commitGroup;
        internal int CommitReadVersionLimit => Volatile.Read(ref _commitGroup)?.ReadVersionLimit ?? int.MaxValue;
        internal IEnumerable<int> PendingCommitVersions => Volatile.Read(ref _commitGroup)?.PendingVersions ?? System.Linq.Enumerable.Empty<int>();

        // Snapshot capture must not initialize the lazy writer: an open failure
        // would occur before its pin was registered. Any published grouped version
        // already has a group, initialized before append and index confirmation.
        internal void CaptureCommitDependency(TransactionPages pages) =>
            Volatile.Read(ref _commitGroup)?.CaptureDependency(pages);

        // Eligibility can disappear while an issued ticket is still pending.
        // Complete through the existing group even after unsupported device sync
        // downgrades new commits to OS-cache flushes. EnsureDurable still flushes
        // the writer before retiring the ticket and its reader/checkpoint pins.
        // Returns its number among the commits without a proven sync, or 0 when a sync covered it.
        internal long CompleteCommitTicket(long ticket)
        {
            if (ticket == 0) return 0;
#if DEBUG || TESTING
            this.TestCrashPoint("wal-before-ticket-completion");
#endif
            return Volatile.Read(ref _commitGroup)?.EnsureDurable(ticket) ?? 0;
        }

        internal WalCommitGroup CommitGroup
        {
            get
            {
#if NET8_0_OR_GREATER
                // Legacy Shared may not have created its coordination page yet.
                // Its null signals do not grant Direct group-commit eligibility.
                if (_durableCommits && ChecksumsEnabled &&
                    ((!_sharedMode && _signals == null) || _durableCommitPublication != null) && !_logFlushDegraded &&
                    !LogSyncUnverified && ((ChecksummedWalFactory)_logFactory).IsFile &&
                    ((ChecksummedWalStream)this.WalWriter).RawStream.IsPlainFile())
                {
                    var group = Volatile.Read(ref _commitGroup);
                    if (group == null)
                    {
                        group = new WalCommitGroup(this, _state);
                        group = Interlocked.CompareExchange(ref _commitGroup, group, null) ?? group;
                    }
                    return group;
                }
#endif
                return null;
            }
        }

        /// <summary>
        /// Publish a commit after its sync. When a failure stops the engine meanwhile, or is recorded and about to, the commit is
        /// saved all the same: only its publication is missing, which the stop leaves to the next opener's recovery.
        /// </summary>
        internal void PublishCompletedCommit(int version)
        {
            try { this.PublishDurableCommit(version); }
            catch (System.Exception error) when (_state.Stopped || _state.WriteFailure != null)
            {
                LOG($"a saved commit was not published, the engine stopped: {error.Message}", "DISK");
            }
        }

        // Caller owns the writer monitor: exposing SafeFileHandle flushes buffers.
        internal Microsoft.Win32.SafeHandles.SafeFileHandle CaptureCommitHandle(out string path)
        {
            this.SyncCreatedHeader();
            this.GroupSyncStarts();
            var file = (FileStream)((ChecksummedWalStream)this.WalWriter).RawStream;
            path = file.Name;
            return file.SafeFileHandle;
        }

        /// <summary>
        /// The commit group's sync, beside the log's writer. True when it covers the log for certain; false when
        /// another sync of the log ran or failed meanwhile, so that only that one's end tells.
        /// </summary>
        internal bool FlushCommitGroup(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path)
        {
            this.GroupSyncRefused = false;
            _groupCallRunning = true;
            try { this.SyncCommitGroup(handle, path); }
            finally
            {
                using (UninterruptedLock.Enter(_groupCall))
                {
                    _groupCallRunning = false;
                    Monitor.PulseAll(_groupCall);
                }
            }
            var certain = this.LogSyncStandsAlone;
            _groupSyncStoodAlone = certain && !_logFlushDegraded;
            return certain;
        }

        /// <summary>The storage refused the last grouped sync (#2242). The commit group reads it, whose syncs never overlap.</summary>
        internal bool GroupSyncRefused { get; private set; }

        private void SyncCommitGroup(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path)
        {
            try
            {
                NativeFileSync.FlushDevice(handle, path);
                _logSyncProven = true;
            }
            catch (System.Exception error) when (IsDurableFlushUnsupported(error))
            {
                this.GroupSyncRefused = true;
                MarkLogFlushDegraded(error);
            }
            catch (System.Exception error) when (this.NoteLogSyncFailure(error)) { throw; }
            // A concurrent uncertain append may have stopped the engine during the
            // descriptor sync. Do not start a new directory barrier on that instance.
            // A Dispose does not count: it waits for this commit, which is then saved.
            if (!this.LogDirectorySyncPending) return;
            _state.ThrowIfStopped();
            try { SyncLogDirectory(); }
            catch (System.Exception error) when (this.NoteLogSyncFailure(error)) { throw; }
        }
    }
}
