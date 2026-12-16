#if NET8_0_OR_GREATER
using System;
using System.IO;

namespace LiteDB.Engine
{
    /// <summary>
    /// Read-only view of the overlapped WAL writer handle for the checkpoint preflight, which
    /// reads every frame while the writer monitor is held. Same handle, same bytes; only the
    /// per-read cost of FileStream's synchronous reads on an overlapped handle is avoided.
    /// </summary>
    internal sealed class WalPositionalReader : Stream
    {
        private readonly WalFileWrite _file;
        private readonly long _length;
        private long _position;

        internal WalPositionalReader(WalFileWrite file, long length)
        {
            _file = file;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || count > buffer.Length - offset) throw new ArgumentOutOfRangeException(nameof(count));
            if (_position >= _length || count == 0) return 0;
            var read = _file.Read(buffer, offset, (int)Math.Min(count, _length - _position), _position);
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            _ => checked(_length + offset)
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
#endif
