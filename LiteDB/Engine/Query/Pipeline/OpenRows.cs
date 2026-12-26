using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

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
        private readonly TransactionService _transaction;
        private readonly IReadOnlyList<BsonExpression> _indexConditions;
        private readonly Collation _collation;

        // Reads the rest of the result. Null when nothing is left to read or it was read already.
        private Action _readRest;

        // False when no change can matter to the rows that are left
        private bool _followsChanges;

        // The row the caller holds. A scan goes on without reading it again, so changing it is safe.
        private PageAddress _current = PageAddress.Empty;

        private enum Change : byte { Updated, LeftIndex, Deleted }

        // Other rows changed since the query opened. A deleted one stays so when an insert reuses the address.
        private Dictionary<PageAddress, Change> _changed;

        /// <param name="snapshot">Write snapshot the query reads</param>
        /// <param name="transaction">Transaction of the snapshot</param>
        /// <param name="indexConditions">Conditions that the index of the query answers</param>
        /// <param name="collation">Collation of the database</param>
        public OpenRows(Snapshot snapshot, TransactionService transaction, IReadOnlyList<BsonExpression> indexConditions, Collation collation)
        {
            _snapshot = snapshot;
            _transaction = transaction;
            _indexConditions = indexConditions;
            _collation = collation;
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
        /// Called before a document is changed or deleted, or with an empty address before one is added or an index dropped
        /// </summary>
        /// <param name="address">Address of the document, or empty</param>
        /// <param name="document">New content of a changed document, null for a deleted one</param>
        public void BeforeChange(PageAddress address, BsonDocument document)
        {
            if (!address.IsEmpty && address == _current) return;

            var readRest = _readRest;
            _readRest = null;
            readRest?.Invoke();

            if (address.IsEmpty || !_followsChanges) return;

            _changed ??= new Dictionary<PageAddress, Change>();

            if (_changed.TryGetValue(address, out var change) && change == Change.Deleted) return;

            _changed[address] = document == null ? Change.Deleted : this.StaysInIndex(document) ? Change.Updated : Change.LeftIndex;
        }

        /// <summary>
        /// Test the conditions of the index with the document its keys are made from. The stored one can give others: its
        /// dates have the kind the database returns, not the one the caller used. DateTime.MaxValue is an exception: east of
        /// UTC the index reads such a key back as another time than the caller's, so an updated row can be left out.
        /// </summary>
        private bool StaysInIndex(BsonDocument document)
        {
            try
            {
                foreach (var condition in _indexConditions)
                {
                    var result = condition.ExecuteScalar(document, _collation);

                    if (!result.IsBoolean || !result.AsBoolean) return false;
                }

                return true;
            }
            catch (Exception ex) when (!(ex is LiteException { StackExhausted: true }))
            {
                // it has no key: with the index the change itself fails, and after it was dropped it must not
                return false;
            }
        }

        /// <summary>
        /// Return the rows of a source that reads the snapshot while it runs
        /// </summary>
        /// <param name="source">Rows after filters, offset and limit</param>
        /// <param name="getAddress">Document address of a source row</param>
        /// <param name="load">Result of a source row</param>
        /// <param name="reload">Result of a document address, once the source was read to its end</param>
        /// <param name="matches">Tests a document against the conditions the index does not answer</param>
        /// <param name="matchAll">True if every row that was read ahead must be tested, not only changed ones. Asked for each row.</param>
        public IEnumerable<TResult> Follow<TSource, TResult>(IEnumerable<TSource> source, Func<TSource, PageAddress> getAddress,
            Func<TSource, TResult> load, Func<PageAddress, TResult> reload, Func<PageAddress, bool> matches, Func<bool> matchAll)
        {
            List<PageAddress> rest = null;
            ExceptionDispatchInfo error = null;

            using (var rows = source.GetEnumerator())
            {
                _readRest = () =>
                {
                    rest = new List<PageAddress>();
                    error = this.ReadToEnd(rows, row => rest.Add(getAddress(row)));
                    _followsChanges = rest.Count > 0;
                };

                while (rest == null && rows.MoveNext())
                {
                    _current = getAddress(rows.Current);
                    yield return load(rows.Current);
                    _transaction.Safepoint();
                }
            }

            if (rest == null) yield break;

            foreach (var row in this.FollowAddresses(rest, reload, matches, matchAll)) yield return row;

            error?.Throw();
        }

        /// <summary>
        /// Return the rows of a result whose addresses are all known, such as a sorted one
        /// </summary>
        public IEnumerable<TResult> FollowAddresses<TResult>(IEnumerable<PageAddress> addresses,
            Func<PageAddress, TResult> load, Func<PageAddress, bool> matches, Func<bool> matchAll)
        {
            _followsChanges = true;

            foreach (var address in addresses)
            {
                var change = Change.Updated;
                var changed = _changed != null && _changed.TryGetValue(address, out change);

                if (change != Change.Updated || ((changed || matchAll()) && !matches(address)))
                {
                    _transaction.Safepoint();
                    continue;
                }

                _current = address;
                yield return load(address);
                _transaction.Safepoint();
            }
        }

        /// <summary>
        /// Return computed results, such as groups. They combine documents, so the rest is computed before any change.
        /// </summary>
        public IEnumerable<BsonDocument> FollowComputed(IEnumerable<BsonDocument> source)
        {
            List<BsonDocument> rest = null;
            ExceptionDispatchInfo error = null;

            using (var results = source.GetEnumerator())
            {
                _readRest = () =>
                {
                    rest = new List<BsonDocument>();
                    error = this.ReadToEnd(results, rest.Add);
                };

                while (rest == null && results.MoveNext()) yield return results.Current;
            }

            if (rest == null) yield break;

            foreach (var result in rest) yield return result;

            error?.Throw();
        }

        /// <summary>
        /// Read a source to its end. Returns an error of the query itself, such as a condition that fails for one row: it
        /// belongs to the loop, once that reaches the row, and not to the change that is about to start. A failure to read
        /// the file, whatever its type, or to write the transaction is thrown and prevents the change.
        /// </summary>
        private ExceptionDispatchInfo ReadToEnd<T>(IEnumerator<T> source, Action<T> add)
        {
            while (true)
            {
                try
                {
                    if (!source.MoveNext()) return null;
                    add(source.Current);
                }
                catch (Exception ex) when (!EngineState.IsFatal(ex) && !ReadFailure.Is(ex) && _transaction.WriteFailure == null)
                {
                    return ExceptionDispatchInfo.Capture(ex);
                }

                _transaction.Safepoint();
            }
        }
    }
}
