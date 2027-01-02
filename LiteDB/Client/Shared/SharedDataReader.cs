using LiteDB.Engine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB
{
    public class SharedDataReader : IBsonDataReader, ICallReports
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
        private Thread _failedOn;
        private readonly SharedCallFailure _calls;

        public SharedDataReader(IBsonDataReader reader, Action dispose)
        {
            _reader = reader;
            _dispose = dispose;
        }

        internal SharedDataReader(IBsonDataReader reader, Action dispose, bool ownsResources, System.IO.FileStream[] leaseFiles = null,
            SharedCallFailure calls = null)
            : this(reader, dispose)
        {
            _calls = calls;
            if (ownsResources) _cleanup = new SharedReaderCleanup(reader, dispose, leaseFiles: leaseFiles);
        }

        /// <summary>
        /// A reader that keeps its connection's native ownership until disposed. Each read, and
        /// the disposal, runs in a frame of that connection, so a callback it invokes cannot wait
        /// for the ownership through another connection. <paramref name="calls"/> knows what the last
        /// call of the connection failed with.
        /// </summary>
        internal SharedDataReader(IBsonDataReader reader, Action dispose, string ns, object connection, Func<bool> retains, Func<bool> read = null, SharedCallFailure calls = null)
            : this(reader, dispose)
        {
            _read = read;
            _namespace = ns;
            _connection = connection;
            _retains = retains;
            _calls = calls;
            _cleanup = new SharedReaderCleanup(reader, dispose, ns, connection, retains);
        }

        public BsonValue this[string field] => _reader[field];

        public string Collection => _reader.Collection;

        public BsonValue Current => _reader.Current;

        public bool HasValues => _reader.HasValues;

        public bool Read()
        {
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                var read = this.ReadNext();
                // Reading went on after a failed row: that error is history when the result is disposed.
                _failure = null;
                _calls?.Succeeded();
                return read;
            }
            catch (Exception error)
            {
                _failure = error;
                _failedOn = Thread.CurrentThread;
                _calls?.Failed(error);
                failure = ExceptionDispatchInfo.Capture(error);
            }
            failure.Throw();
            return false;
        }

        void ICallReports.Failed(Exception error) => _calls?.Failed(error);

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
                using var reports = CloseReports.Defer();
                try
                {
                    if (_retains == null) this.Close();
                    // Ending the ownership can close its engine, which writes through caller streams.
                    else using (SharedCallFrames.Enter(_namespace, _connection, _retains)) this.Close();
                }
                // The caller has the error that ended the reading: the end of its using block does not replace it (#2803).
                catch (Exception cleanup) when (_failure != null && (_calls == null || _failedOn != Thread.CurrentThread)) { _failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
                // A connection knows whether that was the last thing that happened on this thread, or a later call failed.
                catch (Exception cleanup) when (_calls?.Current is Exception failed) { failed.Attach(SecondaryFailure.SharedRelease, cleanup); }
                // This is the first error, for the ends around this one.
                catch (Exception error) { _calls?.Failed(error); throw; }
            }
            else _cleanup?.Abandon();
        }

        private void Close()
        {
            if (_cleanup != null) { _cleanup.Dispose(); return; }
            var ends = new CleanupSteps();
            ends.Run(_reader.Dispose);
            ends.Run(_dispose);
            ends.ThrowFirst();
        }
    }
}
