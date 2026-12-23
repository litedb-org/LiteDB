using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Memory file reader - must call Dipose after use to return reader into pool
    /// This class is not ThreadSafe - must have 1 instance per thread (get instance from DiskService)
    /// </summary>
    internal class DiskReader : IDisposable
    {
        private readonly EngineState _state;
        private readonly MemoryCache _cache;

        private readonly StreamPool _dataPool;
        private readonly StreamPool _logPool;

        // Rented with the first read of each file and kept for the reader's lifetime.
        private Stream _dataStream;
        private Stream _logStream;
        // The first failure to rent a stream. Later reads of that file report the same one.
        private ExceptionDispatchInfo _dataFailure;
        private ExceptionDispatchInfo _logFailure;
        private Action<long, BufferSlice> _read;

        private int _disposed;
        private readonly DataChecksumPolicy _checksums;

        public DiskReader(EngineState state, MemoryCache cache, StreamPool dataPool, StreamPool logPool, DataChecksumPolicy checksums = null)
        {
            _state = state;
            _cache = cache;
            _dataPool = dataPool;
            _logPool = logPool;
            _checksums = checksums;
        }

        public PageBuffer ReadPage(long position, bool writable, FileOrigin origin)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(DiskReader));
            ENSURE(position % PAGE_SIZE == 0, "invalid page position");

            // rent the stream even if the page is in cache
            if (origin == FileOrigin.Data)
            {
                if (_dataStream == null) Rent(_dataPool, ref _dataStream, ref _dataFailure);
            }
            else if (_logStream == null) Rent(_logPool, ref _logStream, ref _logFailure);
            var factory = _read ??= this.ReadStream;

#if DEBUG || TESTING
            _state.BeforePageRead?.Invoke(position, origin);
#endif

            var page = writable ?
                _cache.GetWritablePage(position, origin, factory) :
                _cache.GetReadablePage(position, origin, factory);

#if DEBUG || TESTING
            try
            {
                Reachability.FaultPoint("SimulateDiskReadFail");
                _state.SimulateDiskReadFail?.Invoke(page);
            }
            catch
            {
                if (writable) _cache.DiscardPage(page);
                else page.Release();
                throw;
            }
#endif

            return page;
        }

        private static void Rent(StreamPool pool, ref Stream stream, ref ExceptionDispatchInfo failure)
        {
            failure?.Throw();
            try
            {
                // Dispose can run on another thread: it must see the stream it returns completely.
                Volatile.Write(ref stream, pool.Rent());
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
                throw;
            }
        }

        /// <summary>
        /// Read bytes from the rented stream of the page's file into its buffer. The cache sets the
        /// origin of a page before it loads it.
        /// </summary>
        private void ReadStream(long position, BufferSlice buffer)
        {
            var stream = ((PageBuffer)buffer).Origin == FileOrigin.Data ? _dataStream : _logStream;

            // can't test "Length" from out-to-date stream
            // ENSURE(stream.Length <= position - PAGE_SIZE, "can't be read from beyond file length");

            stream.Position = position;

            stream.ReadRequired(buffer.Array, buffer.Offset, buffer.Count);
            if (_checksums != null && !(stream is ChecksummedWalStream)) _checksums.Validate(buffer, position);

            DEBUG(buffer.All(0) == false, "check if are not reading out of file length");
        }

        /// <summary>
        /// Request for a empty, writable non-linked page (same as DiskService.NewPage)
        /// </summary>
        public PageBuffer NewPage()
        {
            return _cache.NewPage();
        }

        /// <summary>
        /// When dispose, return stream to pool
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                var stream = Volatile.Read(ref _dataStream);
                if (stream != null) _dataPool.Return(stream);
            }
            finally
            {
                var stream = Volatile.Read(ref _logStream);
                if (stream != null) _logPool.Return(stream);
            }
        }
    }
}
