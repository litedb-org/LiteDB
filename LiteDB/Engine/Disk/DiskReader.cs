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

        private readonly Lazy<Stream> _dataStream;
        private readonly Lazy<Stream> _logStream;
        private int _disposed;
        private readonly object _end = new object();
        private volatile bool _abandoned;
        private readonly DataChecksumPolicy _checksums;

        public DiskReader(EngineState state, MemoryCache cache, StreamPool dataPool, StreamPool logPool, DataChecksumPolicy checksums = null)
        {
            _state = state;
            _cache = cache;
            _dataPool = dataPool;
            _logPool = logPool;
            _checksums = checksums;

            _dataStream = new Lazy<Stream>(() => _dataPool.Rent());
            _logStream = new Lazy<Stream>(() => _logPool.Rent());
        }

        public PageBuffer ReadPage(long position, bool writable, FileOrigin origin)
        {
            if (_abandoned || Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(DiskReader));
            ENSURE(position % PAGE_SIZE == 0, "invalid page position");

            var stream = origin == FileOrigin.Data ?
                _dataStream.Value :
                _logStream.Value;

#if DEBUG || TESTING
            _state.BeforePageRead?.Invoke(position, origin);
#endif

            var page = writable ?
                _cache.GetWritablePage(position, origin, (pos, buf) => this.ReadStream(stream, pos, buf)) :
                _cache.GetReadablePage(position, origin, (pos, buf) => this.ReadStream(stream, pos, buf));

            // The closing checkpoint may have overwritten this page of the data file with a newer version
            // before it was read. It starts after Abandon, so a page read before that is always the right one.
            if (_abandoned && origin == FileOrigin.Data)
            {
                if (writable) _cache.DiscardPage(page);
                else page.Release();
                throw new ObjectDisposedException(nameof(DiskReader));
            }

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

        /// <summary>
        /// Read bytes from stream into buffer slice
        /// </summary>
        private void ReadStream(Stream stream, long position, BufferSlice buffer)
        {
            // can't test "Length" from out-to-date stream
            // ENSURE(stream.Length <= position - PAGE_SIZE, "can't be read from beyond file length");

            try
            {
                stream.Position = position;
                stream.ReadRequired(buffer.Array, buffer.Offset, buffer.Count);
            }
            catch (Exception ex) when ((ex is EndOfStreamException || ex is ArgumentException) && !(stream is ChecksummedWalStream) && stream.Length < position + PAGE_SIZE)
            {
                // The device answered: a link or the header counts on a page that the file does not have
                throw new LiteException(LiteException.INVALID_DATAFILE_STATE, ex, "page {0} is missing: the data file ends before it", position / PAGE_SIZE);
            }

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
            using var end = UninterruptedLock.Enter(_end);
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (_abandoned)
            {
                this.CloseStreams();
                return;
            }
            try
            {
                if (_dataStream.IsValueCreated) _dataPool.Return(_dataStream.Value);
            }
            finally
            {
                if (_logStream.IsValueCreated) _logPool.Return(_logStream.Value);
            }
        }

        /// <summary>
        /// The engine closes while a call may still be reading here: release the files at once. The
        /// streams never go back to their pools, where the closing checkpoint could rent one that this
        /// call is still moving. A stream the call opens meanwhile is closed by <see cref="Dispose"/>.
        /// </summary>
        internal void Abandon()
        {
            using var end = UninterruptedLock.Enter(_end);
            // A call that is just ending returned the streams already: they belong to the pools again.
            if (_disposed != 0) return;
            _abandoned = true;
            Interlocked.MemoryBarrier();
            // The call has just ended, and its streams are back in their pools: the closing checkpoint may rent them.
            if (Volatile.Read(ref _disposed) != 0) return;
            this.CloseStreams();
        }

        private void CloseStreams()
        {
            try
            {
                if (_dataStream.IsValueCreated) _dataPool.Close(_dataStream.Value);
            }
            finally
            {
                if (_logStream.IsValueCreated) _logPool.Close(_logStream.Value);
            }
        }
    }
}
