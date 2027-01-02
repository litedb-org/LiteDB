using System;
using System.Collections;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// The snapshots of one transaction: one per collection, in the order they were first created (which
    /// decides the page order in the WAL), then the replaced read snapshots that open cursors still use.
    /// </summary>
    internal sealed class TransactionSnapshots : IEnumerable<Snapshot>
    {
        internal const int LinearLimit = 8;

        private Snapshot[] _current = Array.Empty<Snapshot>();
        private int _currentCount;
        // Position by collection name; only for a transaction over more collections than LinearLimit.
        private Dictionary<string, int> _positions;
        // Only for a transaction that writes to a collection one of its open cursors reads.
        private List<Snapshot> _retained;
        // Changed by the first snapshot of a collection only.
        private int _version;

        public int Count => _currentCount + (_retained?.Count ?? 0);

        public bool TryGetValue(string collection, out Snapshot snapshot)
        {
            var index = this.Find(collection);
            snapshot = index >= 0 ? _current[index] : null;
            return index >= 0;
        }

        /// <summary>Add the snapshot of a collection, or replace it at its place.</summary>
        public void Set(string collection, Snapshot snapshot)
        {
            var index = this.Find(collection);
            if (index >= 0)
            {
                _current[index] = snapshot;
                return;
            }

            if (_currentCount == _current.Length) Array.Resize(ref _current, _currentCount == 0 ? 2 : _currentCount * 2);
            if (_positions != null) _positions.Add(collection, _currentCount);
            else if (_currentCount == LinearLimit)
            {
                var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < _currentCount; i++) positions.Add(_current[i].CollectionName, i);
                positions.Add(collection, _currentCount);
                _positions = positions;
            }
            _current[_currentCount++] = snapshot;
            _version++;
        }

        /// <summary>Keep a snapshot that is about to be replaced until the transaction ends.</summary>
        public void Retain(Snapshot snapshot)
        {
            (_retained ??= new List<Snapshot>()).Add(snapshot);
        }

        /// <summary>A retained read snapshot of a collection in this state, or null.</summary>
        public Snapshot FindRetained(string collection, int readVersion)
        {
            if (_retained == null) return null;
            foreach (var snapshot in _retained)
            {
                if (snapshot.Mode == LockMode.Read && snapshot.ReadVersion == readVersion &&
                    string.Equals(snapshot.CollectionName, collection, StringComparison.OrdinalIgnoreCase)) return snapshot;
            }
            return null;
        }

        public void Clear()
        {
            // The count goes first: a running enumeration ends instead of returning cleared entries.
            var count = _currentCount;
            _currentCount = 0;
            _positions = null;
            _retained = null;
            Array.Clear(_current, 0, count);
        }

        private int Find(string collection)
        {
            if (collection == null) throw new ArgumentNullException(nameof(collection));
            if (_positions != null) return _positions.TryGetValue(collection, out var index) ? index : -1;
            for (var i = 0; i < _currentCount; i++)
            {
                if (string.Equals(_current[i].CollectionName, collection, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return -1;
        }

        /// <summary>The snapshot per collection, without the retained ones, that writes to it; null at the end.</summary>
        internal Snapshot NextWritable(ref int index)
        {
            while (index < _currentCount)
            {
                var snapshot = _current[index++];
                if (snapshot.Mode == LockMode.Write) return snapshot;
            }
            return null;
        }

        /// <summary>All snapshots. foreach over this type allocates nothing.</summary>
        public Enumerator GetEnumerator() => new Enumerator(this);
        IEnumerator<Snapshot> IEnumerable<Snapshot>.GetEnumerator() => this.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

        /// <summary>
        /// The current snapshots, then the retained ones. Other threads, such as those of a $snapshots or
        /// $transactions query, use <see cref="TransactionService.CopySnapshots"/>. Only a new collection ends an
        /// enumeration of the current snapshots with an exception: a replaced or retained snapshot does not,
        /// and the end of the transaction just ends it.
        /// </summary>
        internal struct Enumerator : IEnumerator<Snapshot>
        {
            private readonly TransactionSnapshots _snapshots;
            private readonly int _version;
            private int _index;
            private bool _currentDone;
            // The retained snapshots, if there are any when the current ones have been returned.
            private List<Snapshot> _retained;

            internal Enumerator(TransactionSnapshots snapshots)
            {
                _snapshots = snapshots;
                _version = snapshots._version;
                _index = 0;
                _currentDone = false;
                _retained = null;
                this.Current = null;
            }

            public Snapshot Current { get; private set; }

            public bool MoveNext()
            {
                if (!_currentDone)
                {
                    if (_version != _snapshots._version) throw new InvalidOperationException("The transaction opened another collection during the enumeration of its snapshots.");
                    if (_index < _snapshots._currentCount)
                    {
                        this.Current = _snapshots._current[_index++];
                        return true;
                    }
                    _currentDone = true;
                    _index = 0;
                    _retained = _snapshots._retained;
                }

                // Another list, or none, means that the transaction has ended.
                if (_retained == null || !ReferenceEquals(_retained, _snapshots._retained) || _index >= _retained.Count)
                {
                    _retained = null;
                    return false;
                }
                this.Current = _retained[_index++];
                return true;
            }

            object IEnumerator.Current => this.Current;
            void IEnumerator.Reset() => throw new NotSupportedException();
            public void Dispose() { }
        }
    }
}
