using System;
using System.Collections;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Implement internal thread-safe Stream using lock control - A single instance of ConcurrentStream are not multi thread,
    /// but multiples ConcurrentStream instances using same stream base will support concurrency.
    /// The wrappers of a base stream that may hold a write after it returned (any but a MemoryStream)
    /// share its <see cref="HeldWrites"/>: an access by another wrapper (a reader's seek) first
    /// flushes what the stream holds for the writer, and a failure there is handed to the writer.
    /// </summary>
    internal class ConcurrentStream : Stream
    {
        private readonly Stream _stream;
        private readonly bool _canWrite;
        private readonly bool _leaveOpen;
        private readonly HeldWrites _held;

        // No usual file system takes space in smaller parts.
        private const int SMALLEST_BLOCK = 1024;

        // Pages that Reserve has looked at. Only the writer's wrapper has them.
        private BitArray _reserved;

        private long _position = 0;

        public ConcurrentStream(Stream stream, bool canWrite, bool leaveOpen, HeldWrites held)
        {
            _stream = stream;
            _canWrite = canWrite;
            _leaveOpen = leaveOpen;
            _held = held;
        }

        /// <summary>The caller's stream; use it only under its lock.</summary>
        internal Stream Stored => _stream;

        public override bool CanRead => _stream.CanRead;

        public override bool CanSeek => _stream.CanSeek;

        public override bool CanWrite => _canWrite;

        public override long Length
        {
            get
            {
                using (UninterruptedLock.Enter(_stream))
                {
                    _held?.WriteOn(_stream, this);
                    return _stream.Length;
                }
            }
        }

        public override long Position { get => _position; set => _position = value; }

        public override void Flush()
        {
            using (UninterruptedLock.Enter(_stream))
            {
                this.BeforeWrite();
                try { _stream.Flush(); }
                catch { _held?.Heard(); throw; }
                _held?.Flushed();
            }
        }

        internal void FlushToDisk()
        {
            using (UninterruptedLock.Enter(_stream))
            {
                this.BeforeWrite();
                try { _stream.FlushToDisk(); }
                catch { _held?.Heard(); throw; }
                _held?.Flushed();
            }
        }

        public override void SetLength(long value)
        {
            // WAL rollback can truncate while another wrapper is reading.
            using (UninterruptedLock.Enter(_stream))
            {
                this.BeforeWrite();
                _reserved = null;
                try { _stream.SetLength(value); }
                catch { _held?.Heard(); throw; }
            }
        }

        /// <summary>
        /// Make the storage below a caller's stream take the pages at <paramref name="positions"/> now, before
        /// anything it already holds is overwritten. Throws when it cannot. The length alone promises nothing
        /// (<see cref="EngineSettings.InitialSize"/> and copies leave holes in a file), so zeros are written behind
        /// the end and again over what reads as zeros. New pages are synced: some file systems report a full disk only then
        /// (a BufferedStream does not pass the sync on).
        /// </summary>
        internal void Reserve(long[] positions)
        {
            using (UninterruptedLock.Enter(_stream))
            {
                // Even asking for the length costs a commit time.
                if (_reserved != null && Array.TrueForAll(positions, this.IsReserved)) return;
                this.BeforeWrite();
                var current = _stream.Length;
                var length = current;
                foreach (var position in positions) length = Math.Max(length, position + PAGE_SIZE);
                if (_stream.GetType() == typeof(MemoryStream))
                {
                    // The caller may keep it, and one over a fixed array cannot grow. It has no holes.
                    if (length > current) _stream.SetLength(length);
                    return;
                }
                var newPages = length > current;
                var syncing = false;
                try
                {
                    byte[] page = null;
                    foreach (var position in positions)
                    {
                        if (position + PAGE_SIZE > current || this.IsReserved(position)) continue;
                        newPages |= this.FillEmptyBlocks(position, page ??= new byte[PAGE_SIZE]);
                    }
                    if (length > current)
                    {
                        // This stream takes its file when it is moved past its limit in memory, not when it is written.
                        if (_stream is TempStream) _stream.Position = length;
                        this.WriteZeros(current, length, false);
                    }
                    // Almost every page has empty blocks. They are not worth a sync: a local file system refuses the write.
                    syncing = newPages;
                    if (newPages) _stream.FlushToDisk();
                }
                catch
                {
                    _held?.Heard();
                    // Best effort: the next open trims part of a page, and the database never uses pages behind its last one.
                    try { if (_stream.Length > current) _stream.SetLength(current); } catch (Exception) { }
                    // The failed sync can have lost earlier bytes that only the cache still has, and the next one
                    // succeeds without them. See DiskService.SyncPublishedHeader.
                    if (syncing) DiskService.RewriteQuietly(_stream, 0, long.MaxValue);
                    throw;
                }
                if (newPages) _held?.Flushed();
                foreach (var position in positions) this.SetReserved(position);
            }
        }

        private bool IsReserved(long position)
        {
            var index = position / PAGE_SIZE;
            return _reserved != null && index < _reserved.Length && _reserved[(int)index];
        }

        private void SetReserved(long position)
        {
            var index = checked((int)(position / PAGE_SIZE));
            _reserved ??= new BitArray(1024);
            if (index >= _reserved.Length) _reserved.Length = (int)Math.Min(int.MaxValue, Math.Max(index + 1L, _reserved.Length * 2L));
            _reserved[index] = true;
        }

        /// <summary>
        /// Write the zeros of a page again: a file that was copied with holes takes space for them only now.
        /// Returns whether it was a whole page, which may never have been written.
        /// </summary>
        private bool FillEmptyBlocks(long position, byte[] page)
        {
            _stream.Position = position;
            _stream.ReadRequired(page, 0, PAGE_SIZE);
            var start = 0;
            for (var end = 0; end <= PAGE_SIZE; end += SMALLEST_BLOCK)
            {
                if (end < PAGE_SIZE && IsEmpty(page, end, SMALLEST_BLOCK)) continue;
                if (end > start)
                {
                    this.WriteZeros(position + start, position + end, true);
                }
                if (start == 0 && end == PAGE_SIZE) return true;
                start = end + SMALLEST_BLOCK;
            }
            return false;
        }

        private static bool IsEmpty(byte[] page, int offset, int count)
        {
            for (var i = offset; i < offset + count; i++)
            {
                if (page[i] != 0) return false;
            }
            return true;
        }

        /// <summary>
        /// Between data (<paramref name="inside"/>), what goes through a buffering stream is flushed in parts of one
        /// block: a BufferedStream repeats a refused write behind the part of it that succeeded, over the next bytes.
        /// </summary>
        private void WriteZeros(long position, long end, bool inside)
        {
            // Other streams must not repeat a refused write at all, and their Flush can be expensive.
            inside &= _stream is BufferedStream || _stream is FileStream;
            var zeros = new byte[(int)Math.Min(end - position, 128 * PAGE_SIZE)];
#if NET6_0_OR_GREATER
            // Past the buffer of the stream, which would keep refused bytes and fail again at its next use or Dispose.
            // A subclass may define its own writes.
            var file = _stream.GetType() == typeof(FileStream) ? ((FileStream)_stream).SafeFileHandle : null;
#endif
            for (int count; position < end; position += count)
            {
                count = (int)Math.Min(end - position, zeros.Length);
#if NET6_0_OR_GREATER
                if (file != null)
                {
                    RandomAccess.Write(file, new ReadOnlySpan<byte>(zeros, 0, count), position);
                    continue;
                }
#endif
                if (inside) count = (int)Math.Min(count, SMALLEST_BLOCK - position % SMALLEST_BLOCK);
                _stream.Position = position;
                _stream.Write(zeros, 0, count);
                if (inside) _stream.Flush();
            }
        }

        /// <summary>Before a write, flush or truncation: hear that a held write of this wrapper was torn, and write on another's.</summary>
        private void BeforeWrite()
        {
            if (_held == null) return;
            _held.ThrowIfTorn(this);
            _held.WriteOn(_stream, this);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen) _stream.Dispose();
            base.Dispose(disposing);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            using (UninterruptedLock.Enter(_stream))
            {
                var position =
                    origin == SeekOrigin.Begin ? offset :
                    origin == SeekOrigin.Current ? _position + offset :
                    _position - offset;

                _position = position;

                return _position;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            // lock internal stream and set position before read
            using (UninterruptedLock.Enter(_stream))
            {
                _held?.WriteOn(_stream, this);
                _stream.Position = _position;
                var read = _stream.Read(buffer, offset, count);
                _position = _stream.Position;
                return read;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_canWrite == false) throw new NotSupportedException("Current stream are readonly");

            // lock internal stream and set position before write
            using (UninterruptedLock.Enter(_stream))
            {
                this.BeforeWrite();
                // Held from here: a write that fails part-way may leave part of it in the stream.
                _held?.Wrote(this);
                try
                {
                    _stream.Position = _position;
                    _stream.Write(buffer, offset, count);
                }
                catch { _held?.Heard(); throw; }
                _position = _stream.Position;
            }
        }
    }
}
