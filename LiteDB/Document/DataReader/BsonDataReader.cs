using LiteDB.Engine;
using LiteDB.Utils;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// Class to read void, one or a collection of BsonValues. Used in SQL execution commands and query returns. Use local data source (IEnumerable[BsonDocument])
    /// </summary>
    public class BsonDataReader : IBsonDataReader, IEndedReader
    {
        private readonly IEnumerator<BsonValue> _source = null;
        private readonly EngineState _state = null;
        private readonly string _collection = null;
        private readonly bool _hasValues;

        private BsonValue _current = null;
        private bool _isFirst;
        private bool _disposed = false;
        private Exception _failure;


        /// <summary>
        /// Initialize with no value
        /// </summary>
        internal BsonDataReader()
        {
            _hasValues = false;
        }

        /// <summary>
        /// Initialize with a single value
        /// </summary>
        internal BsonDataReader(BsonValue value, string collection = null)
        {
            _current = value;
            _isFirst = _hasValues = true;
            _collection = collection;
        }

        /// <summary>
        /// Initialize with an IEnumerable data source
        /// </summary>
        internal BsonDataReader(IEnumerable<BsonValue> values, string collection, EngineState state)
        {
            _collection = collection;
            _source = values.GetEnumerator();
            _state = state;

            try
            {
                _state.Validate();

                if (_source.MoveNext())
                {
                    _hasValues = _isFirst = true;
                    _current = _state.ReadTransform(_collection, _source.Current);
                }
            }
            catch (Exception ex)
            {
                _failure = ex;
                try
                {
                    this.Dispose();
                }
                finally
                {
                    _state.Handle(ex);
                }
                throw;
            }
        }

        void IEndedReader.StopOnDamage(Exception cleanup) => _state?.Handle(cleanup);

        internal MemoryCache SharedPageCache => _state?.Disk?.Cache;

        /// <summary>
        /// Return if has any value in result
        /// </summary>
        public bool HasValues => _hasValues;

        /// <summary>
        /// Return current value
        /// </summary>
        public BsonValue Current => _current;

        /// <summary>
        /// Return collection name
        /// </summary>
        public string Collection => _collection;

        /// <summary>
        /// Move cursor to next result. Returns true if read was possible
        /// </summary>
        public bool Read()
        {
            if (!_hasValues) return false;

            if (_isFirst)
            {
                _isFirst = false;
                return true;
            }
            else
            {
                if (_source != null)
                {
                    var open = false;
                    try
                    {
                        _state.Validate(); // checks if engine still open
                        open = true;
                        var read = _source.MoveNext(); // can throw any error here
                        if (read) _current = _state.ReadTransform(_collection, _source.Current);
                        // Reading went on after a failed row: that error is history when the reader is disposed.
                        _failure = null;
                        return read;
                    }
                    catch (Exception ex)
                    {
                        _failure = ex;
                        if (open) _state.Handle(ex);
                        throw;
                    }
                }
                else
                {
                    return false;
                }
            }
        }

        public BsonValue this[string field]
        {
            get
            {
                return _current.AsDocument[field] ?? BsonValue.Null;
            }
        }

        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        ~BsonDataReader()
        {
            this.Dispose(false);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            _disposed = true;

            if (disposing)
            {
                try { _source?.Dispose(); }
                // The caller has the error that ended the reading: the end of its using block does not replace it (#2803).
                catch (Exception cleanup) when (_failure != null)
                {
                    _failure.Attach(SecondaryFailure.QueryRelease, cleanup);
                    // Nobody else hears that the file turned out damaged. Later calls name the first of two errors.
                    _state?.Handle(_failure);
                    _state?.Handle(cleanup);
                }
            }
        }
    }
}
