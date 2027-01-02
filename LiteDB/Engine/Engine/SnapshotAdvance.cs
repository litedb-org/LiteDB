using System;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        // Retention bounds apply to idle Shared snapshots, after their last query released.
        internal bool CanRetainSharedSnapshot => !_state.Disposed &&
            !_sortDisk.HasSpilled &&
            _disk.Cache.AllocatedBytes <= 4L * 1024 * 1024 &&
            _disk.GetFileLength(FileOrigin.Log) <= 4L * 1024 * 1024;

        /// <summary>The read streams of this idle Shared snapshot hold no .NET file lock (<see cref="HoldReadLocks"/>).</summary>
        internal bool ReadLocksReleased => Volatile.Read(ref _readLocksReleased);
        private bool _readLocksReleased;

        /// <summary>
        /// An idle Shared snapshot keeps its read streams, but not the lock .NET takes with them on Unix, so that
        /// File.Create and File.Copy may replace the files. Before the snapshot is used again the lock is taken
        /// back; when it cannot be, <see cref="ReadLocksReleased"/> stays true and the snapshot must not be used.
        /// </summary>
        internal void HoldReadLocks(bool hold)
        {
            if (hold != _readLocksReleased) return;
            var held = hold && _disk.HoldReadLocks(true);
            Volatile.Write(ref _readLocksReleased, !held);
            if (!held) _disk.HoldReadLocks(false);
        }

        /// <summary>
        /// Experimental coordinator: advance this read-only snapshot engine to the newest
        /// transactions appended since it opened or last advanced; see
        /// <see cref="WalIndexService.ExtendIndex"/> for the preconditions. The caller
        /// guarantees that no query runs on this engine meanwhile.
        /// </summary>
        internal int AdvanceSnapshot()
        {
            _state.Validate();
            if (!_settings.ReadOnly) throw new InvalidOperationException("Only a read-only snapshot engine can advance.");
            var version = _walIndex.ExtendIndex(_header);
            // Compact schemas are cached per collection page; a newer schema page may exist now.
            _disk.ClearSchemaCache();
            return version;
        }

#if DEBUG || TESTING
        /// <summary>Test hook: the WAL index and header bytes, for comparing an advanced snapshot with a fresh one.</summary>
        internal string DescribeSnapshot()
        {
            var header = new byte[PAGE_SIZE];
            Buffer.BlockCopy(_header.Buffer.Array, _header.Buffer.Offset, header, 0, PAGE_SIZE);
            return _walIndex.DescribeIndex() + ";h=" + Convert.ToBase64String(header);
        }
#endif
    }
}
