using System;
using System.Linq;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    internal partial class TransactionService
    {
        /// <summary>
        /// Get a snapshot to read <paramref name="collection"/> in the state in which this transaction reads
        /// <paramref name="other"/>. Snapshots are per collection, each from its first use, so a commit that changed both
        /// collections can lie between two of them. The snapshot of the other collection is created here if there is none
        /// yet: one created later could be newer.
        /// When this transaction itself wrote to <paramref name="collection"/> only, and other commits came between, the
        /// state of the other collection is older than those writes, and they are not seen.
        /// </summary>
        public Snapshot CreateSnapshotInStateOf(string collection, string other)
        {
            this.ThrowIfCutOff();
            if (!_snapshots.TryGetValue(other, out var state)) state = this.CreateSnapshot(LockMode.Read, other, false);

            if (_snapshots.TryGetValue(collection, out var current))
            {
                if (IsSameState(current, state)) return this.CreateSnapshot(LockMode.Read, collection, false);

                // Not in place of the current snapshot: other queries of this transaction go on with that one.
                var earlier = _cursorSnapshots.FirstOrDefault(x => x.Mode == LockMode.Read && x.ReadVersion == state.ReadVersion &&
                    string.Equals(x.CollectionName, collection, StringComparison.OrdinalIgnoreCase));
                if (earlier != null) return earlier;
            }

            if (this.WriteFailure != null) throw WriteFailed(this.WriteFailure);

            var snapshot = this.NewSnapshot(LockMode.Read, collection, false, state);

            // Other threads list the snapshots for $transactions and $snapshots.
            using (UninterruptedLock.Enter(_snapshots))
            {
                if (current == null) _snapshots[collection] = snapshot;
                else _cursorSnapshots.Add(snapshot);
            }

            return snapshot;
        }

        /// <summary>
        /// A write snapshot holds the lock of its collection: no other transaction has changed that since. So with one of
        /// <paramref name="state"/>, no commit that changed both collections lies after it, and with an earlier one of
        /// <paramref name="current"/>, none lies between the two.
        /// </summary>
        private static bool IsSameState(Snapshot current, Snapshot state) => current.ReadVersion == state.ReadVersion ||
            state.Mode == LockMode.Write && (current.Mode == LockMode.Write || current.ReadVersion > state.ReadVersion) ||
            current.Mode == LockMode.Write && current.ReadVersion < state.ReadVersion;
    }
}
