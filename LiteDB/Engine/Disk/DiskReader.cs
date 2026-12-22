using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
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

        // Created with the first read of each file and kept for the reader's lifetime.
        private Lazy<Stream> _dataStream;
        private Lazy<Stream> _logStream;
        private Action<long, BufferSlice> _readData;
        private Action<long, BufferSlice> _readLog;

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
            Action<long, BufferSlice> factory;
            if (origin == FileOrigin.Data)
            {
                _ = (_dataStream ??= new Lazy<Stream>(_dataPool.Rent)).Value;
                factory = _readData ??= this.ReadData;
            }
            else
            {
                _ = (_logStream ??= new Lazy<Stream>(_logPool.Rent)).Value;
                factory = _readLog ??= this.ReadLog;
            }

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

        private void ReadData(long position, BufferSlice buffer) => this.ReadStream(_dataStream.Value, position, buffer);

        private void ReadLog(long position, BufferSlice buffer) => this.ReadStream(_logStream.Value, position, buffer);

        /// <summary>
        /// Read bytes from stream into buffer slice
        /// </summary>
        private void ReadStream(Stream stream, long position, BufferSlice buffer)
        {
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
                if (_dataStream?.IsValueCreated == true) _dataPool.Return(_dataStream.Value);
            }
            finally
            {
                if (_logStream?.IsValueCreated == true) _logPool.Return(_logStream.Value);
            }
        }
    }
}
