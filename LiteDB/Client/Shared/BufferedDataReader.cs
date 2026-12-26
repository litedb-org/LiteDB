using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// A completed result held in memory. It owns no engine, lock or lease.
    /// A failure met while producing it is raised after the rows that preceded it.
    /// </summary>
    internal sealed class BufferedDataReader : IBsonDataReader, ICallReports
    {
        private readonly IReadOnlyList<BsonValue> _values;
        private readonly ExceptionDispatchInfo _failure;
        private int _index = -1;

        private readonly SharedCallFailure _calls;
        private Exception _end;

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

        /// <summary>
        /// The query behind the rows could not be ended. Takes the error when the rows end with one, which it is attached to
        /// once the caller gets that; when the caller stops before, Dispose throws it.
        /// </summary>
        internal bool TakeEnd(Exception cleanup)
        {
            if (_failure == null) return false;
            if (_end == null) _end = cleanup;
            else _end.Attach(SecondaryFailure.SharedRelease, cleanup);
            return true;
        }

        public string Collection { get; }

        public bool HasValues => _values.Count > 0;

        // Like BsonDataReader, the first value is current before the first Read.
        public BsonValue Current => _values.Count == 0 ? null : _values[Math.Max(_index, 0)];

        public BsonValue this[string field] => this.Current.AsDocument[field] ?? BsonValue.Null;

        public bool Read()
        {
            if (_index + 1 >= _values.Count)
            {
                if (_failure == null)
                {
                    _calls?.Succeeded();
                    return false;
                }
                var error = _failure.SourceException;
                if (_end != null) error.Attach(SecondaryFailure.SharedRelease, _end);
                _end = null;
                _calls?.Failed(error);
                _failure.Throw();
            }
            _index++;
            _calls?.Succeeded();
            return true;
        }

        void ICallReports.Failed(Exception error) => _calls?.Failed(error);

        public void Dispose()
        {
            var end = _end;
            _end = null;
            if (end == null) return;
            if (_calls?.Current is Exception failed) failed.Attach(SecondaryFailure.SharedRelease, end);
            else
            {
                // This is the first error, for the ends around this one.
                _calls?.Failed(end);
                ExceptionDispatchInfo.Capture(end).Throw();
            }
        }
    }
}
