using LiteDB.Engine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB
{
    public class SharedDataReader : IBsonDataReader
    {
        private readonly IBsonDataReader _reader;
        private readonly Action _dispose;
        private readonly Func<bool> _read;
        // Set when the reader streams under its connection's native ownership.
        private readonly string _namespace;
        private readonly object _connection;
        private readonly Func<bool> _retains;
        private readonly SharedReaderCleanup _cleanup;

        private int _disposed;
        private Exception _failure;
        private readonly Func<Exception> _stopped;

        public SharedDataReader(IBsonDataReader reader, Action dispose)
        {
            _reader = reader;
            _dispose = dispose;
        }

        internal SharedDataReader(IBsonDataReader reader, Action dispose, bool ownsResources, System.IO.FileStream[] leaseFiles = null)
            : this(reader, dispose)
        {
            if (ownsResources) _cleanup = new SharedReaderCleanup(reader, dispose, leaseFiles: leaseFiles);
        }

        /// <summary>
        /// A reader that keeps its connection's native ownership until disposed. Each read, and
        /// the disposal, runs in a frame of that connection, so a callback it invokes cannot wait
        /// for the ownership through another connection. <paramref name="stopped"/> is the failure that stopped the
        /// engine it reads from, or null.
        /// </summary>
        internal SharedDataReader(IBsonDataReader reader, Action dispose, string ns, object connection, Func<bool> retains, Func<bool> read = null, Func<Exception> stopped = null)
            : this(reader, dispose)
        {
            _read = read;
            _namespace = ns;
            _connection = connection;
            _retains = retains;
            _stopped = stopped;
            _cleanup = new SharedReaderCleanup(reader, dispose, ns, connection, retains);
        }

        public BsonValue this[string field] => _reader[field];

        public string Collection => _reader.Collection;

        public BsonValue Current => _reader.Current;

        public bool HasValues => _reader.HasValues;

        public bool Read()
        {
            try
            {
                var read = this.ReadNext();
                // Reading went on after a failed row: that error is history when the result is disposed.
                _failure = null;
                return read;
            }
            catch (Exception error)
            {
                _failure = error;
                throw;
            }
        }

        private bool ReadNext()
        {
            if (_retains == null) return _reader.Read();
            using (SharedCallFrames.Enter(_namespace, _connection, _retains)) return _read != null ? _read() : _reader.Read();
        }

        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        ~SharedDataReader()
        {
            this.Dispose(false);
        }

        protected virtual void Dispose(bool disposing)
        {
            // Atomic admission: the callback ends one mutex recursion and one engine user.
            // Two threads disposing at once must not both run it, or the second would end
            // another reader's ownership and could close the engine under it.
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            if (disposing)
            {
                try
                {
                    if (_retains == null) this.Close();
                    // Ending the ownership can close its engine, which writes through caller streams.
                    else using (SharedCallFrames.Enter(_namespace, _connection, _retains)) this.Close();
                }
                // The caller has the error that ended the reading: the end of its using block does not replace it (#2803).
                catch (Exception cleanup) when (_failure != null) { _failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
                // Nor does it replace the error of another call, which stopped the engine and is on its way through this block.
                catch (Exception cleanup) when (_stopped?.Invoke() is Exception stopped)
                {
                    stopped.Attach(SecondaryFailure.SharedRelease, cleanup);
                    stopped.InnerException?.Attach(SecondaryFailure.SharedRelease, cleanup);
                }
            }
            else _cleanup?.Abandon();
        }

        private void Close()
        {
            if (_cleanup != null) { _cleanup.Dispose(); return; }
            try { _reader.Dispose(); }
            finally { _dispose(); }
        }
    }
}
