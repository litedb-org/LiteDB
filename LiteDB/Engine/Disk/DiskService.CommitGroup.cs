using System.Collections.Generic;
using System.IO;
using System.Threading;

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
        internal void CompleteCommitTicket(long ticket)
        {
            if (ticket == 0) return;
#if DEBUG || TESTING
            this.TestCrashPoint("wal-before-ticket-completion");
#endif
            Volatile.Read(ref _commitGroup)?.EnsureDurable(ticket);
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

        // Caller owns the writer monitor: exposing SafeFileHandle flushes buffers.
        internal Microsoft.Win32.SafeHandles.SafeFileHandle CaptureCommitHandle(out string path)
        {
            this.SyncCreatedHeader();
            this.GroupSyncStarts();
            var file = (FileStream)((ChecksummedWalStream)this.WalWriter).RawStream;
            path = file.Name;
            return file.SafeFileHandle;
        }

        internal void FlushCommitGroup(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string path)
        {
            try
            {
                NativeFileSync.FlushDevice(handle, path);
                _logSyncProven = true;
            }
            catch (System.Exception error) when (IsDurableFlushUnsupported(error))
            {
                MarkLogFlushDegraded(error);
            }
            // A concurrent uncertain append may have stopped the engine during the
            // descriptor sync. Do not start a new directory barrier on that instance.
            // A Dispose does not count: it waits for this commit, which is then saved.
            _state.ThrowIfStopped();
            SyncLogDirectory();
        }
    }
}
