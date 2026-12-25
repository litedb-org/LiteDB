using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    /// <summary>
    /// Appends are ordered by the header/writer monitors. Device barriers are
    /// serialized separately and cover exactly the ticket captured before sync.
    /// No thread waits to collect a batch: the first committer syncs immediately.
    /// </summary>
    internal sealed class WalCommitGroup
    {
        private readonly DiskService _disk;
        private readonly EngineState _state;
        private readonly object _sync = new object();
        private long _appended;
        private long _durable;
        private long _writerSynced;
        private long _writerSyncedAlone;
        private bool _syncFailed;
        // The oldest ticket whose sync the storage refused while no other sync covered it, and the number of the commits from there on.
        private long _refusedFrom = long.MaxValue;
        private long _refusedNumber;
        private int _appendedVersion;
        private int _readVersionLimit = int.MaxValue;
        private readonly List<int> _pendingVersions = new List<int>();

        internal WalCommitGroup(DiskService disk, EngineState state)
        {
            _disk = disk;
            _state = state;
        }

        internal int ReadVersionLimit => Volatile.Read(ref _readVersionLimit);
        // Checkpoint owns the WAL writer monitor. Every pending barrier can expose
        // a prefix, so retaining only the current reader limit would be insufficient.
        internal IEnumerable<int> PendingVersions => _pendingVersions;

        // Caller holds the WAL writer monitor. The newest issued ticket that no barrier
        // has retired yet, or 0. A non-grouped commit appended behind it joins this ticket.
        internal long PendingTicket => _appended > _durable ? _appended : 0;

        // Caller holds the WAL writer monitor, before WAL-index publication. Every
        // write of _appended is atomic, so CaptureDependency can read it lock-free.
        internal long Append(int previousVersion, int version)
        {
#if DEBUG || TESTING
            OwnershipAssertions.RequireHeld(_disk.WalWriterLock, "WAL append requires the writer monitor.");
#endif
            if (_appended == _durable) Volatile.Write(ref _readVersionLimit, previousVersion);
            _appendedVersion = version;
            _pendingVersions.Add(version);
            return Interlocked.Increment(ref _appended);
        }

        // Snapshot capture owns the index lock. A version it can see was confirmed
        // under that lock by the thread that appended it, after Append returned, so
        // acquiring the index lock orders that increment before this atomic read: the
        // ticket covers every visible version. A later, not yet published append may
        // be included conservatively. Waiting for the writer monitor here kept the
        // index lock (and the header publication lock) for another writer's whole WAL
        // batch and stalled unrelated readers (AS2-PERF-04).
        internal void CaptureDependency(TransactionPages pages)
        {
            var appended = Interlocked.Read(ref _appended);
            if (appended > pages.CommitTicket) pages.CommitTicket = appended;
        }

        internal bool TryCommit(TransactionService transaction, HeaderPage header)
        {
            if (transaction.Pages.HasCommitCallbacks || transaction.OpenCursorCount != 0) return false;
            using (UninterruptedLock.Enter(header))
            {
                transaction.Pages.DeferCommitSync = true;
                transaction.PersistAndConfirm();
                // Writers may build on the appended version. Readers are pinned
                // at ReadVersionLimit until a successful sync covers that version.
                transaction.ReleaseCommitSnapshots();
            }
            return true;
        }

        /// <summary>
        /// The engine is closing: wait for the device sync that is running, if any. It uses the handle of the
        /// log, so closing the stream does not close the file before the sync ends; the next engine could not
        /// open its log for writing on Windows until then. No later sync starts, since the engine is disposed.
        /// The sync needs only the writer monitor besides this one, and a failed sync ends the engine after it
        /// has left both. Like the syncs of the close checkpoint, this has no time limit.
        /// </summary>
        internal void WaitForSync()
        {
#if DEBUG || TESTING
            OwnershipAssertions.RequireNotHeld(_disk.WalWriterLock, "The running sync needs the WAL writer to end.");
#endif
            using (UninterruptedLock.Enter(_sync)) { }
        }

        /// <summary>
        /// The log's writer synced the log, and its name, with everything appended so far. Only a stopped engine asks for that: while
        /// it runs, every commit completes through its own barrier, which also moves the readers' limit.
        /// <paramref name="alone"/>: no sync of this group ran beside it, so none that fails later takes it back. Otherwise that
        /// sync's success says the same.
        /// Caller holds the WAL writer monitor.
        /// </summary>
        internal void LogSynced(bool alone)
        {
            Interlocked.Exchange(ref _writerSynced, _appended);
            if (alone) Interlocked.Exchange(ref _writerSyncedAlone, _appended);
        }

        /// <summary>
        /// For an exception filter: a sync of this group failed. The system reports lost writes once per open
        /// file, and the checkpoint syncs the same one: its later success does not cover them.
        /// Caller holds <see cref="_sync"/>.
        /// </summary>
        internal bool NoteFailedSync()
        {
            _syncFailed = true;
            return false;
        }

        /// <summary>
        /// A sync covered the commit before the engine stopped or a Dispose began, so what failed then is not this
        /// commit's (#2821), unless that failure shows a damaged file. Caller holds <see cref="_sync"/>.
        /// </summary>
        private bool Saved(long ticket) => _state.Closing
            ? !EngineState.ShowsDamage(_state.Failure) &&
                (_durable >= ticket || Interlocked.Read(ref _writerSyncedAlone) >= ticket || (!_syncFailed && Interlocked.Read(ref _writerSynced) >= ticket))
            : _durable >= ticket;

        /// <summary>The number of the commit when the storage refused its sync, or 0. Caller holds <see cref="_sync"/>.</summary>
        private long Unsaved(long ticket) => ticket >= _refusedFrom ? _refusedNumber : 0;

        /// <summary>
        /// A sync of this group ended for all tickets up to <paramref name="target"/>, or the storage refused it.
        /// Caller holds <see cref="_sync"/> and the WAL writer monitor.
        /// </summary>
        private void Completed(long target, bool refused)
        {
            var covered = Math.Max(_durable, Interlocked.Read(ref _writerSynced));
            _durable = target;
            // A sync by the log's writer beside this one covered later commits too. None failed, so a
            // sync that fails after them does not take that back.
            Interlocked.Exchange(ref _writerSyncedAlone, Interlocked.Read(ref _writerSynced));
            if (!refused) _refusedFrom = long.MaxValue;
            else if (covered < target)
            {
                _refusedFrom = Math.Min(_refusedFrom, covered + 1);
                _refusedNumber = _disk.NumberUnsavedCommit();
            }
        }

        /// <summary>Returns the commit's number when it completed without a proven sync, or 0 (<see cref="DiskService.MayBeLost"/>).</summary>
        internal long EnsureDurable(long ticket)
        {
            Exception failure = null;
            var ownsFailure = false;
            var saved = false;
            var syncing = false;
            using (UninterruptedLock.Enter(_sync))
            {
                try
                {
                    // A sync that a Dispose overtook still saved what it covered: say so to every commit in it.
                    if (this.Saved(ticket)) return this.Unsaved(ticket);
                    _state.Validate();
                    long target;
                    int version;
                    Microsoft.Win32.SafeHandles.SafeFileHandle handle;
                    string path;
                    using (UninterruptedLock.Enter(_disk.WalWriterLock))
                    {
                        _state.Validate();
                        target = _appended;
                        version = _appendedVersion;
                        try
                        {
#if DEBUG || TESTING
                            _disk.TestCrashPoint("wal-before-batch-flush");
#endif
                            ((Stream)_disk.WalWriterLock).Flush();
                            // The SafeFileHandle getter itself flushes FileStream buffers.
                            // Capture it while writes are excluded, never during the sync.
                            handle = _disk.CaptureCommitHandle(out path);
                        }
                        catch (Exception error)
                        {
                            // Padding or a buffered write can tear here. Publish the stop
                            // before releasing the writer, as for WriteLogDisk's uncertain batch.
                            failure = AsWriteFailure(error);
                            ownsFailure = BeginStop(failure);
                            throw failure;
                        }
                    }
#if DEBUG || TESTING
                    _disk.TestCrashPoint("wal-before-durable-flush");
#endif
                    // Another appender can have stopped the engine since target capture.
                    _state.Validate();
                    syncing = true;
                    var certain = _disk.FlushCommitGroup(handle, path);
                    syncing = false;
#if DEBUG || TESTING
                    _disk.TestCrashPoint("wal-after-durable-flush");
#endif
                    using (UninterruptedLock.Enter(_disk.WalWriterLock))
                    {
                        // The frames are on the device, also when a Dispose closed the engine during the sync (it
                        // waits for this commit, WaitForSync), or a failure stopped it. Only two failures count: a
                        // damaged file, and another sync of the log that failed beside this one. The system reports lost
                        // writes once, so this sync may have succeeded without them.
                        if (!certain) _disk.RequireNoLogSyncFailure();
                        _disk.GroupSyncEnded(synced: true);
                        if (EngineState.ShowsDamage(_state.Failure)) _state.ThrowIfStopped();
                        this.Completed(target, _disk.GroupSyncRefused);
                        var remove = 0;
                        while (remove < _pendingVersions.Count && _pendingVersions[remove] <= version) remove++;
                        _pendingVersions.RemoveRange(0, remove);
                        Volatile.Write(ref _readVersionLimit, target == _appended ? int.MaxValue : version);
                        return this.Unsaved(ticket);
                    }
                }
                // Not caught: a Dispose closed the engine before the sync, and no sync starts after that. Nothing
                // failed. The commit is in the log, so only the next open decides about it. (A filter, because .NET 8
                // Native AOT sends an exception that leaves an earlier catch into a later one that contains a lock:
                // dotnet/runtime#101772, fixed in .NET 9 by dotnet/runtime#104531, not in .NET 8.)
                catch (Exception error) when (!(error is LiteException { ErrorCode: LiteException.ENGINE_DISPOSED } && _state.ClosedByDispose))
                {
                    // Publish before another waiter can become leader. Teardown
                    // runs below, outside both monitors, as for ordinary commits.
                    if (failure == null)
                    {
                        failure = AsWriteFailure(error);
                        using (UninterruptedLock.Enter(_disk.WalWriterLock))
                        {
                            if (syncing) _disk.GroupSyncEnded(synced: false);
                            ownsFailure = BeginStop(failure);
                        }
                    }
                    saved = this.Saved(ticket);
                }
            }
            _state.CompleteStop(failure, ownsFailure);
            if (!saved) throw failure;
            return 0;
        }

        private static IOException AsWriteFailure(Exception error) =>
            error as IOException ?? new IOException("WAL durable flush failed.", error);

        // Caller holds the writer monitor. Record the causal failure before making
        // the engine terminal; later waiters must preserve that first diagnostic.
        private bool BeginStop(Exception failure)
        {
            if (!_state.Stopped && !_state.Disposed)
                _disk.RecordWriteFailure("A grouped WAL flush", WriteFailure.InFile(failure, FileOrigin.Log));
            return _state.BeginStop(failure);
        }
    }
}
