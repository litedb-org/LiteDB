using LiteDB.Engine;
using LiteDB.Utils;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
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
        private readonly bool _skipReadTransform;
        private readonly string _collection = null;
        private readonly bool _hasValues;

        private BsonValue _current = null;
        private bool _isFirst;
        private bool _disposed = false;
        private Exception _failure;
        private bool _handled;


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
        internal BsonDataReader(IEnumerable<BsonValue> values, string collection, EngineState state, bool skipReadTransform = false)
        {
            _skipReadTransform = skipReadTransform;
            _collection = collection;
            _source = values.GetEnumerator();
            _state = state;
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard

            try
            {
                _state.Validate();

                if (_source.MoveNext())
                {
                    _hasValues = _isFirst = true;
                    _current = this.Transform(_source.Current);
                }
                return;
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
                this.SetFailure(ex);
                try
                {
                    this.Dispose();
                }
                finally
                {
                    this.HandleFailure();
                    failure = _state.ReplaceInterrupted(failure);
                }
            }

            failure.Throw();
        }

        private BsonValue Transform(BsonValue value) => _skipReadTransform ? value : _state.ReadTransform(_collection, value);

        private void SetFailure(Exception ex)
        {
            _failure = ex;
            _handled = false;
        }

        // Once: that ends the record of an error of the caller's code, and a second time it would stop the engine.
        private void HandleFailure()
        {
            if (_handled) return;
            _handled = true;
            _state?.Handle(_failure);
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
                    ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
                    var open = false;
                    try
                    {
                        _state.Validate(); // checks if engine still open
                        open = true;
                        var read = _source.MoveNext(); // can throw any error here
                        if (read) _current = this.Transform(_source.Current);
                        // Reading went on after a failed row: that error is history when the reader is disposed.
                        _failure = null;
                        return read;
                    }
                    catch (Exception ex)
                    {
                        failure = ExceptionDispatchInfo.Capture(ex);
                        this.SetFailure(ex);
                        _handled = !open;
                        this.HandleFailure();
                        if (open) failure = _state.ReplaceInterrupted(failure);
                    }

                    failure.Throw();
                }

                return false;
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
                catch (Exception cleanup)
                {
                    if (_failure == null)
                    {
                        // A write that reads its documents from here must not take this for an error of the caller
                        _state?.CallerFailures.ReleaseFailed(cleanup);
                        throw;
                    }
                    // The caller has the error that ended the reading: the end of its using block does not replace it (#2803).
                    _failure.Attach(SecondaryFailure.QueryRelease, cleanup);
                    // Nobody else hears that the file turned out damaged. Later calls name the first of two errors.
                    this.HandleFailure();
                    _state?.Handle(cleanup);
                }
            }
        }
    }
}
