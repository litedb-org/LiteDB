using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// A completed result held in memory. It owns no engine, lock or lease.
    /// A failure met while producing it is raised after the rows that preceded it.
    /// </summary>
    internal sealed class BufferedDataReader : IBsonDataReader
    {
        private readonly IReadOnlyList<BsonValue> _values;
        private readonly ExceptionDispatchInfo _failure;
        private int _index = -1;

        private readonly SharedCallFailure _calls;

        /// <param name="values">The rows.</param>
        /// <param name="collection">Where they are from.</param>
        /// <param name="failure">What ended the query behind them.</param>
        /// <param name="calls">Told of that failure when the caller reaches it.</param>
        internal BufferedDataReader(IReadOnlyList<BsonValue> values, string collection, ExceptionDispatchInfo failure = null,
            SharedCallFailure calls = null)
        {
            _calls = calls;
            _values = values;
            _failure = failure;
            this.Collection = collection;
        }

        /// <summary>What the caller gets behind the rows, or null: an error of the end of the query is attached to it.</summary>
        internal Exception Failure => _failure?.SourceException;

        public string Collection { get; }

        public bool HasValues => _values.Count > 0;

        // Like BsonDataReader, the first value is current before the first Read.
        public BsonValue Current => _values.Count == 0 ? null : _values[Math.Max(_index, 0)];

        public BsonValue this[string field] => this.Current.AsDocument[field] ?? BsonValue.Null;

        public bool Read()
        {
            if (_index + 1 >= _values.Count)
            {
                if (_failure == null) return false;
                _calls?.Failed(_failure.SourceException);
                _failure.Throw();
            }
            _index++;
            _calls?.Succeeded();
            return true;
        }

        public void Dispose()
        {
        }
    }
}
