using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// The rows an open query still has to return from a write snapshot, which its own transaction can change between two
    /// rows. Until another row changes the query streams. Just before that change the rest of its result is read and kept
    /// as document addresses, so a later delete or insert cannot break, shorten, repeat or extend the result.
    /// An address belongs to one document for as long as that document exists: updates keep it.
    /// </summary>
    internal sealed class OpenRows
    {
        private readonly Snapshot _snapshot;
        private readonly Action _safepoint;

        // Reads the rest of the result. Null when nothing is left to read or it was read already.
        private Action _readRest;

        // The row the caller holds. A scan has left it before returning it, so changing it is safe.
        private PageAddress _current = PageAddress.Empty;

        // Other rows changed since the query opened. True = deleted, and stays so when an insert reuses the address.
        private Dictionary<PageAddress, bool> _changed;

        public OpenRows(Snapshot snapshot, Action safepoint)
        {
            _snapshot = snapshot;
            _safepoint = safepoint;
        }

        /// <summary>
        /// Start to follow the changes of the snapshot
        /// </summary>
        public void Open() => _snapshot.AddOpenRows(this);

        /// <summary>
        /// Stop following changes. A result can be disposed on another thread than its transaction's: after this returns
        /// no change is reading from the query anymore, so its pipeline can be disposed.
        /// </summary>
        public void Close() => _snapshot.RemoveOpenRows(this);

        /// <summary>
        /// Called before a document is changed or deleted, or with an empty address before any other change of an index.
        /// </summary>
        public void BeforeChange(PageAddress address, bool deleted)
        {
            if (!address.IsEmpty && address == _current) return;

            var readRest = _readRest;
            _readRest = null;
            readRest?.Invoke();

            if (address.IsEmpty) return;

            _changed ??= new Dictionary<PageAddress, bool>();
            _changed[address] = deleted || (_changed.TryGetValue(address, out var gone) && gone);
        }

        /// <summary>
        /// Return the rows of a source that reads the snapshot while it runs
        /// </summary>
        /// <param name="source">Rows after filters, offset and limit</param>
        /// <param name="getAddress">Document address of a source row</param>
        /// <param name="load">Result of a source row</param>
        /// <param name="reload">Result of a document address, once the source was read to its end</param>
        /// <param name="matches">Tests a changed document against the query's filters</param>
        public IEnumerable<TResult> Follow<TSource, TResult>(IEnumerable<TSource> source, Func<TSource, PageAddress> getAddress,
            Func<TSource, TResult> load, Func<PageAddress, TResult> reload, Func<PageAddress, bool> matches)
        {
            List<PageAddress> rest = null;

            using (var rows = source.GetEnumerator())
            {
                _readRest = () =>
                {
                    rest = new List<PageAddress>();

                    while (rows.MoveNext())
                    {
                        rest.Add(getAddress(rows.Current));
                        _safepoint();
                    }
                };

                while (rest == null && rows.MoveNext())
                {
                    _current = getAddress(rows.Current);
                    yield return load(rows.Current);
                    _safepoint();
                }

                _readRest = null;
            }

            if (rest == null) yield break;

            foreach (var row in this.FollowAddresses(rest, reload, matches)) yield return row;
        }

        /// <summary>
        /// Return the rows of a result whose addresses are all known, such as a sorted one
        /// </summary>
        public IEnumerable<TResult> FollowAddresses<TResult>(IEnumerable<PageAddress> addresses,
            Func<PageAddress, TResult> load, Func<PageAddress, bool> matches)
        {
            foreach (var address in addresses)
            {
                if (_changed != null && _changed.TryGetValue(address, out var deleted) && (deleted || !matches(address)))
                {
                    _safepoint();
                    continue;
                }

                _current = address;
                yield return load(address);
                _safepoint();
            }
        }

        /// <summary>
        /// Return computed results, such as groups. They combine documents, so the rest is computed before any change.
        /// </summary>
        public IEnumerable<BsonDocument> FollowComputed(IEnumerable<BsonDocument> source)
        {
            List<BsonDocument> rest = null;

            using (var results = source.GetEnumerator())
            {
                _readRest = () =>
                {
                    rest = new List<BsonDocument>();

                    while (results.MoveNext()) rest.Add(results.Current);
                };

                while (rest == null && results.MoveNext()) yield return results.Current;

                _readRest = null;
            }

            if (rest == null) yield break;

            foreach (var result in rest) yield return result;
        }
    }
}
