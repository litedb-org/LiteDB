using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;

namespace LiteDB.Utils
{
    /// <summary>
    /// The results of a query, each through a map of the caller's types. The reader does not see that the map failed, so
    /// the failure of its end is attached here (#2803). As with a LINQ Select, a caller that drives the enumerator can
    /// go on behind a result that could not be mapped, which an iterator method does not allow.
    /// </summary>
    internal sealed class QueryResults<T> : IEnumerable<T>
    {
        private readonly Func<IBsonDataReader> _open;
        private readonly Func<BsonValue, T> _map;
        private readonly Action<Exception, Exception> _attached;

        /// <param name="open">Runs the query, for each enumeration.</param>
        /// <param name="map">Makes the result.</param>
        /// <param name="attached">Told of the first error, and of one of the end that is only attached to it.</param>
        internal QueryResults(Func<IBsonDataReader> open, Func<BsonValue, T> map, Action<Exception, Exception> attached = null)
        {
            _open = open;
            _map = map;
            _attached = attached;
        }

        public IEnumerator<T> GetEnumerator() => new Enumerator(this);

        IEnumerator IEnumerable.GetEnumerator() => this.GetEnumerator();

        private sealed class Enumerator : IEnumerator<T>
        {
            private readonly QueryResults<T> _results;
            private IBsonDataReader _reader;
            private Exception _failure;
            private bool _ended;

            internal Enumerator(QueryResults<T> results) => _results = results;

            public T Current { get; private set; }

            object IEnumerator.Current => this.Current;

            public bool MoveNext()
            {
                if (_ended) return false;
                var read = false;
                ExceptionDispatchInfo failure = null; // thrown after the catch block, see NestingGuard
                try
                {
                    if (_reader == null) _reader = _results._open();
                    read = _reader.Read();
                }
                catch (Exception error)
                {
                    this.End(error);
                    failure = ExceptionDispatchInfo.Capture(error);
                }
                failure?.Throw();
                if (!read)
                {
                    this.End(null);
                    return false;
                }
                try { this.Current = _results._map(_reader.Current); }
                catch (Exception error) when (error.Note(out _failure)) { throw; }
                // The caller went on after a failed result: that error is history when the reading ends.
                _failure = null;
                return true;
            }

            public void Dispose() => this.End(_failure);

            public void Reset() => throw new NotSupportedException();

            private void End(Exception failure)
            {
                _ended = true;
                this.Current = default;
                var reader = _reader;
                _reader = null;
                // This result ends now, and those and the transaction handles around it next.
                if (failure != null) (reader as ICallReports)?.Failed(failure);
                try { reader?.Dispose(); }
                catch (Exception cleanup) when (failure != null)
                {
                    failure.Attach(SecondaryFailure.QueryRelease, cleanup);
                    if (_results._attached != null) _results._attached(failure, cleanup);
                    else (reader as IEndedReader)?.StopOnDamage(cleanup);
                }
            }
        }
    }
}
