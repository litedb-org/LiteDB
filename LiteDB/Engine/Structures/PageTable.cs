using System;
using System.Collections;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Values by page ID for one transaction: the pages a snapshot holds, or the WAL positions of the pages
    /// it wrote. Nearly every transaction touches a handful of pages, so up to <see cref="LinearLimit"/>
    /// entries are searched in their array, and only larger tables get hash buckets.
    /// </summary>
    /// <remarks>
    /// The enumeration order becomes the page order in the WAL. Recovery does not need it: only the
    /// confirming page must come last, and the writer sees to that. It is exactly the order of the
    /// <see cref="Dictionary{TKey,TValue}"/> used before (insertion order, except that an addition fills the
    /// most recently removed slot first), so that the log stays comparable byte by byte with older versions.
    /// Clear keeps the capacity.
    /// <para>As with a Dictionary on .NET Core, only an addition ends a running enumeration with an
    /// exception. A removed page is skipped and Clear ends it. A slot can only be used again by an addition.
    /// Diagnostic queries on another thread copy the values instead (<see cref="ValueCollection.CopyTo"/>).</para>
    /// </remarks>
    internal sealed class PageTable<T> : IReadOnlyDictionary<uint, T>
    {
        internal const int InitialCapacity = 4;
        internal const int LinearLimit = 8;

        // Next holds the 0-based next entry of the bucket, or -1. A removed entry stores the next free
        // slot as FreeBase - slot, which is always below -1.
        private const int End = -1;
        private const int FreeBase = -3;

        private struct Entry
        {
            internal T Value;
            internal uint Key;
            internal int Next;
        }

        private Entry[] _entries = Array.Empty<Entry>();
        // 1-based entry numbers; null while the table is searched linearly.
        private int[] _buckets;
        // Entries in use including removed ones.
        private int _used;
        private int _free = End;
        private int _freeCount;
        // Changed by additions only.
        private int _version;

        public int Count => _used - _freeCount;

        public T this[uint key]
        {
            get => this.TryGetValue(key, out var value) ? value : throw new KeyNotFoundException($"Page {key} is not in this table.");
            set
            {
                var index = this.Find(key);
                if (index >= 0) _entries[index].Value = value;
                else this.Add(key, value);
            }
        }

        public bool ContainsKey(uint key) => this.Find(key) >= 0;

        public bool TryGetValue(uint key, out T value)
        {
            var index = this.Find(key);
            value = index >= 0 ? _entries[index].Value : default;
            return index >= 0;
        }

        public bool Remove(uint key)
        {
            var index = this.Find(key);
            if (index < 0) return false;

            if (_buckets != null)
            {
                ref var bucket = ref _buckets[this.Bucket(key)];
                if (bucket - 1 == index) bucket = _entries[index].Next + 1;
                else
                {
                    var previous = bucket - 1;
                    while (_entries[previous].Next != index) previous = _entries[previous].Next;
                    _entries[previous].Next = _entries[index].Next;
                }
            }

            _entries[index].Value = default;
            _entries[index].Next = FreeBase - _free;
            _free = index;
            _freeCount++;
            return true;
        }

        public void Clear()
        {
            // The count goes first: a running enumeration ends instead of returning cleared entries.
            var used = _used;
            _used = 0;
            _free = End;
            _freeCount = 0;
            if (_buckets != null) Array.Clear(_buckets, 0, _buckets.Length);
            Array.Clear(_entries, 0, used);
        }

        private void Add(uint key, T value)
        {
            int index;
            if (_freeCount > 0)
            {
                index = _free;
                _free = FreeBase - _entries[index].Next;
                _freeCount--;
            }
            else
            {
                if (_used == _entries.Length) this.Grow();
                index = _used++;
            }

            ref var entry = ref _entries[index];
            entry.Key = key;
            entry.Value = value;
            entry.Next = End;
            if (_buckets != null) this.Link(index);
            _version++;
        }

        private int Find(uint key)
        {
            if (_buckets == null)
            {
                for (var i = 0; i < _used; i++)
                {
                    if (_entries[i].Key == key && _entries[i].Next >= End) return i;
                }
                return -1;
            }

            var index = _buckets[this.Bucket(key)] - 1;
            while (index >= 0 && _entries[index].Key != key) index = _entries[index].Next;
            return index;
        }

        // Only a table without removed entries grows, so every entry is linked again.
        private void Grow()
        {
            var capacity = _entries.Length == 0 ? InitialCapacity : checked(_entries.Length * 2);
            var entries = new Entry[capacity];
            Array.Copy(_entries, entries, _used);
            var buckets = capacity > LinearLimit ? new int[capacity] : null;

            // Assigned together: a failed allocation leaves the table as it was.
            _entries = entries;
            _buckets = buckets;
            if (buckets == null) return;
            for (var i = 0; i < _used; i++) this.Link(i);
        }

        private void Link(int index)
        {
            ref var bucket = ref _buckets[this.Bucket(_entries[index].Key)];
            _entries[index].Next = bucket - 1;
            bucket = index + 1;
        }

        // The bucket count is a power of two; the multiplication spreads regularly spaced page IDs.
        private int Bucket(uint key) => (int)((unchecked(key * 0x9E3779B1u) >> 8) & (uint)(_buckets.Length - 1));

        /// <summary>The values in table order. foreach over this type allocates nothing.</summary>
        public ValueCollection Values => new ValueCollection(this);

        public Enumerator GetEnumerator() => new Enumerator(this);

        public IEnumerable<uint> Keys
        {
            get { foreach (var pair in this) yield return pair.Key; }
        }

        IEnumerable<T> IReadOnlyDictionary<uint, T>.Values => this.Values;
        IEnumerator<KeyValuePair<uint, T>> IEnumerable<KeyValuePair<uint, T>>.GetEnumerator() => this.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

        internal struct Enumerator : IEnumerator<KeyValuePair<uint, T>>
        {
            private readonly PageTable<T> _table;
            private readonly int _version;
            private int _index;

            internal Enumerator(PageTable<T> table)
            {
                _table = table;
                _version = table._version;
                _index = -1;
                this.Current = default;
            }

            // A copy: the entry can be removed before the caller reads this.
            public KeyValuePair<uint, T> Current { get; private set; }

            public bool MoveNext()
            {
                if (_version != _table._version) throw new InvalidOperationException("A page was added to the table during its enumeration.");
                while (++_index < _table._used)
                {
                    ref var entry = ref _table._entries[_index];
                    if (entry.Next < End) continue;
                    this.Current = new KeyValuePair<uint, T>(entry.Key, entry.Value);
                    return true;
                }
                _index = _table._used;
                this.Current = default;
                return false;
            }

            object IEnumerator.Current => this.Current;
            void IEnumerator.Reset() => throw new NotSupportedException();
            public void Dispose() { }
        }

        internal readonly struct ValueCollection : IReadOnlyCollection<T>, ICollection<T>
        {
            private readonly PageTable<T> _table;

            internal ValueCollection(PageTable<T> table) => _table = table;

            public int Count => _table.Count;

            /// <summary>Like the values of a Dictionary: checks no version, so another thread may change the table meanwhile
            /// (see <see cref="UnsynchronizedCopy"/>), unless it outgrows <paramref name="array"/>.</summary>
            public void CopyTo(T[] array, int arrayIndex)
            {
                var entries = _table._entries;
                var used = Math.Min(_table._used, entries.Length);
                for (var i = 0; i < used; i++)
                {
                    if (entries[i].Next >= End) array[arrayIndex++] = entries[i].Value;
                }
            }

            bool ICollection<T>.IsReadOnly => true;
            bool ICollection<T>.Contains(T item) => throw new NotSupportedException();
            void ICollection<T>.Add(T item) => throw new NotSupportedException();
            void ICollection<T>.Clear() => throw new NotSupportedException();
            bool ICollection<T>.Remove(T item) => throw new NotSupportedException();

            public ValueEnumerator GetEnumerator() => new ValueEnumerator(_table);
            IEnumerator<T> IEnumerable<T>.GetEnumerator() => this.GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();
        }

        internal struct ValueEnumerator : IEnumerator<T>
        {
            // Not readonly: MoveNext changes it.
            private Enumerator _entries;

            internal ValueEnumerator(PageTable<T> table) => _entries = new Enumerator(table);

            public bool MoveNext() => _entries.MoveNext();
            public T Current => _entries.Current.Value;
            object IEnumerator.Current => this.Current;
            void IEnumerator.Reset() => throw new NotSupportedException();
            public void Dispose() { }
        }
    }
}
