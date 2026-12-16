using System;
using System.IO;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>Maps logical 8 KiB pages to plaintext pages plus a 64-byte trailer.</summary>
    internal sealed class ChecksummedWalStream : Stream
    {
        private readonly Stream _stream;
        private readonly WalChecksum _checksum;
        private byte[] _frame = new byte[WalChecksum.FrameSize];
        private BufferSlice _page, _metadata;
        private readonly WalFileAllocation _allocation = new WalFileAllocation();
        private readonly WritebackHint _writeback = new WritebackHint();
        private long _position;
#if NET8_0_OR_GREATER
        private readonly bool _useNativeFileWrite;
        private WalFileWrite _fileWrite;
        private readonly bool _earlyFlushEnabled, _forceEarlyFlush;
        private readonly Func<Exception> _earlyFlushFault;
        private WalEarlyFlush _earlyFlush;
        internal WalEarlyFlush EarlyFlush => _earlyFlush;
#endif

        /// <summary>
        /// A reader over the raw WAL through the writer's overlapped handle when frames already go
        /// through <see cref="WalFileWrite"/>, else the raw stream. Caller holds the writer monitor.
        /// </summary>
        internal Stream RawReader()
        {
#if NET8_0_OR_GREATER
            if (_fileWrite != null) return new WalPositionalReader(_fileWrite, _stream.Length);
#endif
            return _stream;
        }
        internal WalChecksum.Frame LastFrame { get; private set; }
        internal Stream RawStream => _stream;
        private long ContentLength => Math.Max(0, _stream.Length - _checksum.JournalBytes);
        internal long TrailingBytes => _checksum.Enabled ? WalPadding.TrailingBytes(ContentLength) : ContentLength % PAGE_SIZE;

        internal ChecksummedWalStream(Stream stream, WalChecksum checksum, bool useNativeFileWrite = false,
            bool earlyFlush = false, bool forceEarlyFlush = false, Func<Exception> earlyFlushFault = null)
        {
            _stream = stream;
            _checksum = checksum;
#if NET8_0_OR_GREATER
            _useNativeFileWrite = useNativeFileWrite;
            // Production: only overlapped Windows handles, where a flush does not serialize writes.
            _earlyFlushEnabled = earlyFlush && stream.GetType() == typeof(FileStream) && (forceEarlyFlush ||
                (((FileStream)stream).IsAsync && System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                    System.Runtime.InteropServices.OSPlatform.Windows)));
            _forceEarlyFlush = forceEarlyFlush;
            _earlyFlushFault = earlyFlushFault;
#endif
            SetFrameSlices();
        }

        public override bool CanRead => _stream.CanRead;
        public override bool CanSeek => _stream.CanSeek;
        public override bool CanWrite => _stream.CanWrite;
        public override long Length => _checksum.Enabled ? ContentLength / WalChecksum.FrameSize * PAGE_SIZE : ContentLength;
        public override long Position { get => _checksum.Enabled ? _position : _stream.Position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_checksum.Enabled)
            {
                var start = _stream.Position;
                var length = _stream.Read(buffer, offset, count);
                var confirmation = _checksum.LegacyConfirmationPosition + BasePage.P_IS_CONFIRMED;
                if (_checksum.LegacyConfirmationPosition >= 0 && start <= confirmation && confirmation < start + length)
                    buffer[offset + (int)(confirmation - start)] = 1;
                return length;
            }
            CheckPage(count);
            _stream.Position = _position / PAGE_SIZE * WalChecksum.FrameSize;
            var read = _stream.ReadFully(_frame, 0, WalChecksum.FrameSize);
            if (read == 0) return 0;
            if (read != WalChecksum.FrameSize) throw new PageChecksumException(FileOrigin.Log, _position);
            LastFrame = _checksum.Validate(_page, _metadata, _position);
            Buffer.BlockCopy(_frame, 0, buffer, offset, PAGE_SIZE);
            _position += PAGE_SIZE;
            return PAGE_SIZE;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_checksum.JournalBytes != 0)
            {
                Reachability.Sometimes("refusal:wal-append-during-header-publication");
                throw new IOException("Cannot append WAL pages during header publication.");
            }
            if (!_checksum.Enabled)
            {
                _stream.Write(buffer, offset, count);
                return;
            }
            CheckPage(count);
            Buffer.BlockCopy(buffer, offset, _frame, 0, PAGE_SIZE);
            var frame = _checksum.Prepare(_page, _metadata, _position);
            var physical = _position / PAGE_SIZE * WalChecksum.FrameSize;
            _stream.Position = physical;
            _allocation.Reserve(_stream, physical + WalChecksum.FrameSize);
            WriteFrame(WalChecksum.FrameSize);
            _checksum.Accept(_page, _position, frame);
            _position += PAGE_SIZE;
        }

        /// <summary>
        /// Writes a final appended checksummed frame and its compatibility
        /// zeros in one bounded physical write. This is deliberately limited
        /// to the engine's plain FileStream WAL; wrappers and caller streams
        /// retain the ordinary frame-then-pad path.
        /// </summary>
        internal void WriteFinalPadded(byte[] buffer, int offset)
        {
            if (!_checksum.Enabled || _checksum.JournalBytes != 0 || _stream.GetType() != typeof(FileStream))
            {
                Write(buffer, offset, PAGE_SIZE);
                return;
            }

            CheckPage(PAGE_SIZE);
            var physical = checked(_position / PAGE_SIZE * WalChecksum.FrameSize);
            var end = checked(physical + WalChecksum.FrameSize);
            var aligned = WalPadding.AlignedLength(end);
            var count = checked((int)(aligned - physical));
            // Only writers taking the combined path need the extra capacity.
            // Reuse it for later frames; readers keep their single-frame buffer.
            if (_frame.Length < count)
            {
                Array.Resize(ref _frame, 2 * PAGE_SIZE);
                SetFrameSlices();
            }
            Buffer.BlockCopy(buffer, offset, _frame, 0, PAGE_SIZE);
            var frame = _checksum.Prepare(_page, _metadata, _position);
            Array.Clear(_frame, WalChecksum.FrameSize, count - WalChecksum.FrameSize);
            _stream.Position = physical;
            _allocation.Reserve(_stream, aligned);
            WriteFrame(count);
            _checksum.Accept(_page, _position, frame);
            _position += PAGE_SIZE;
        }

        private void WriteFrame(int count)
        {
#if NET8_0_OR_GREATER
            // Created under the writer monitor: exposing the handle flushes FileStream buffers.
            if (_earlyFlushEnabled) (_earlyFlush ??= new WalEarlyFlush((FileStream)_stream, _earlyFlushFault)).Written(count);
            if (_useNativeFileWrite && _stream.GetType() == typeof(FileStream) && ((FileStream)_stream).IsAsync &&
                System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                    System.Runtime.InteropServices.OSPlatform.Windows))
            {
                (_fileWrite ??= new WalFileWrite((FileStream)_stream)).Write(_frame, 0, count);
                return;
            }
#endif
            _stream.Write(_frame, 0, count);
            _writeback.Written(_stream, count);
        }

        private void SetFrameSlices()
        {
            _page = new BufferSlice(_frame, 0, PAGE_SIZE);
            _metadata = new BufferSlice(_frame, PAGE_SIZE, WalChecksum.MetadataSize);
        }

        private void CheckPage(int count)
        {
            if (count != PAGE_SIZE || _position % PAGE_SIZE != 0)
                throw new ArgumentException("Checksummed WAL I/O requires one aligned page.");
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            if (!_checksum.Enabled) return _stream.Seek(offset, origin);
            var position = origin == SeekOrigin.Begin ? offset :
                checked((origin == SeekOrigin.Current ? _position : Length) + offset);
            if (position < 0) throw new IOException("Cannot seek before the WAL.");
            return _position = position;
        }

        public override void SetLength(long value)
        {
            if (_checksum.Enabled && value % PAGE_SIZE != 0) throw new ArgumentException("WAL length must be page aligned.");
            var length = _checksum.Enabled ? checked(value / PAGE_SIZE * WalChecksum.FrameSize) : value;
            _stream.SetLength(_checksum.Enabled ? WalPadding.AlignedLength(length) : length);
            _allocation.Reset();
            // CryptoStream can forward an empty final write on dispose. Do not
            // let a borrowed stream position re-extend a truncated memory WAL.
            if (_stream.Position > length) _stream.Position = length;
            if (_position > value) _position = value;
            _checksum.JournalBytes = 0;
            _checksum.LegacyConfirmationPosition = -1;
        }

        private void Pad()
        {
            if (_checksum.Enabled && _checksum.JournalBytes == 0)
                WalPadding.Pad(_stream, Length / PAGE_SIZE * WalChecksum.FrameSize);
        }

        public override void Flush()
        {
            Pad();
            _stream.Flush();
#if NET8_0_OR_GREATER
            // End of a WAL batch: the frames are written; let a pool thread start syncing them.
            _earlyFlush?.Start();
#endif
        }

        internal void FlushToDisk()
        {
            DrainEarlyFlush();
            Pad();
            _stream.FlushToDisk();
        }

        /// <summary>
        /// Before any device barrier of this WAL: wait for a running early flush and report its
        /// failure, which may have consumed the error this barrier would otherwise see.
        /// </summary>
        internal void DrainEarlyFlush()
        {
#if NET8_0_OR_GREATER
            _earlyFlush?.Drain();
#endif
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
#if NET8_0_OR_GREATER
                // No early flush may run past close.
                _earlyFlush?.Close();
#endif
                try { _stream.Dispose(); }
                finally
                {
#if NET8_0_OR_GREATER
                    _fileWrite?.Dispose();
#endif
                }
            }
            base.Dispose(disposing);
        }
    }
}
