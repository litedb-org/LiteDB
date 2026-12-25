using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    /// <summary>
    /// Manage multiple open readonly Stream instances from same source (file). 
    /// Support single writer instance
    /// Close all Stream on dispose
    /// [ThreadSafe]
    /// </summary>
    internal class StreamPool : IDisposable
    {
        private readonly Stack<Stream> _pool = new Stack<Stream>();
        private readonly bool _appendOnly;
        private Lazy<Stream> _writer;
        private readonly IStreamFactory _factory;
        private Stream _createdWriter;
        private int _disposed;

        // Opens of a file that have not finished yet. Dispose waits for them.
        private readonly object _openGate = new object();
        private int _opening;

#if DEBUG || TESTING
        // Test hook: this pool passed its last check and is about to open its file.
        internal Action BeforeOpen;
#endif

        public StreamPool(IStreamFactory factory, bool appendOnly)
        {
            _factory = factory;
            this.OpensByPath = factory is FileStreamFactory || factory is ChecksummedWalFactory { IsFile: true };

            _appendOnly = appendOnly;
            _writer = this.NewWriter();
        }

        private Lazy<Stream> NewWriter() => new Lazy<Stream>(() => this.CreateWriter(_appendOnly), true);

        /// <summary>
        /// The writer, opened again if its last open failed: Lazy would repeat that failure for ever. Only for a sort
        /// file. The writers of the database files keep a failed open, which stops the engine.
        /// </summary>
        public Stream OpenWriter()
        {
            var writer = Volatile.Read(ref _writer);
            try { return writer.Value; }
            catch
            {
                Interlocked.CompareExchange(ref _writer, this.NewWriter(), writer);
                throw;
            }
        }

        /// <summary>
        /// This pool opens a file by its name. Otherwise it wraps a stream that exists already: nothing is
        /// opened or deleted, and the callbacks of a caller's stream may dispose the engine from inside.
        /// </summary>
        internal bool OpensByPath { get; }

        /// <summary>
        /// Get single Stream writer instance
        /// </summary>
        public Lazy<Stream> Writer => _writer;

        /// <summary>
        /// Rent a Stream reader instance
        /// </summary>
        public Stream Rent()
        {
            this.ThrowIfDisposed();
            if (!this.TryTake(out var stream))
            {
                stream = this.Open(false, false);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                if (_factory.CloseOnDispose) stream.Dispose();
                throw new ObjectDisposedException(nameof(StreamPool));
            }
            return stream;
        }

        /// <summary>
        /// After use, return Stream reader instance
        /// </summary>
        public void Return(Stream stream)
        {
            using (UninterruptedLock.Enter(_pool)) _pool.Push(stream);
            // Either Dispose drains this return, or we observe it and drain.
            // The pool transfers ownership to exactly one of those callers.
            if (Volatile.Read(ref _disposed) != 0)
            {
                var errors = new List<Exception>();
                this.DrainReaders(errors);
                if (errors.Count > 0) throw new AggregateException(errors);
            }
        }

        private bool TryTake(out Stream stream)
        {
            using (UninterruptedLock.Enter(_pool))
            {
                stream = _pool.Count == 0 ? null : _pool.Pop();
                return stream != null;
            }
        }

        /// <summary>
        /// Close a rented reader instead of returning it.
        /// </summary>
        public void Close(Stream stream)
        {
            if (_factory.CloseOnDispose) stream.Dispose();
        }

        private Stream CreateWriter(bool appendOnly)
        {
            this.ThrowIfDisposed();
            return this.Open(true, appendOnly);
        }

        /// <summary>
        /// Open the file by its path. An open that began before <see cref="Dispose"/> ends before it returns,
        /// with its stream closed, and none begins later: the file then belongs to whoever opens the database
        /// next. On Windows a late writer kept the next engine from opening its log, which stopped that engine.
        /// </summary>
        private Stream Open(bool canWrite, bool sequential)
        {
            // Lazy keeps an exception of the writer's open: an interrupt here would refuse every later write.
            using (UninterruptedLock.Enter(_openGate))
            {
                this.ThrowIfDisposed();
                _opening++;
            }
            Stream stream = null;
            var closed = false;
            try
            {
#if DEBUG || TESTING
                BeforeOpen?.Invoke();
#endif
                stream = _factory.GetStream(canWrite, sequential);
            }
            finally
            {
                // Also on an interrupted thread: Dispose waits for this count to go down.
                using (UninterruptedLock.Enter(_openGate))
                {
                    closed = Volatile.Read(ref _disposed) != 0;
                    try
                    {
                        // Lazy.IsValueCreated is still false inside its callback. Publish ownership
                        // separately so concurrent disposal cannot miss the writer.
                        if (!closed && canWrite) _createdWriter = stream;
                        if (closed && _factory.CloseOnDispose) stream?.Dispose();
                    }
                    finally
                    {
                        _opening--;
                        Monitor.PulseAll(_openGate);
                    }
                }
            }
            if (closed) throw new ObjectDisposedException(nameof(StreamPool));
            return stream;
        }

        /// <summary>
        /// After this an open has either published its stream or sees that the pool is disposed.
        /// </summary>
        private void WaitForOpens()
        {
            // The files must be released also when the closing thread is interrupted.
            using (UninterruptedLock.Enter(_openGate))
                UninterruptedLock.WaitUntil(_openGate, () => !this.OpensByPath || _opening == 0);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(StreamPool));
        }

        private void DrainReaders(ICollection<Exception> errors)
        {
            while (this.TryTake(out var stream))
            {
                if (_factory.CloseOnDispose) TryDispose(stream, errors);
            }
        }

        /// <summary>
        /// Close all Stream instances (readers/writer)
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            this.WaitForOpens();

            var errors = new List<Exception>();

            this.DrainReaders(errors);
            var writer = Interlocked.Exchange(ref _createdWriter, null);
            if (_factory.CloseOnDispose && writer != null) TryDispose(writer, errors);

            TryDispose(_factory, errors);

            if (errors.Count > 0) throw new AggregateException(errors);
        }

        private static void TryDispose(IDisposable disposable, ICollection<Exception> errors)
        {
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }
    }
}
