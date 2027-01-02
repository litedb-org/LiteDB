#if NET8_0_OR_GREATER
using System;
using System.IO;

namespace LiteDB.Engine
{
    /// <summary>
    /// The WAL writer's overlapped file on Windows. FileStream waits for each read and write of such a handle
    /// like for a lock: Thread.Interrupt ends that wait while the operating system still uses the buffer, and
    /// the engine must stop after a write whose end nobody saw. <see cref="WalFileWrite"/> waits in the
    /// operating system, for every byte of the log: frames, journals, records and encrypted blocks.
    /// It never fills FileStream's own buffer. The WAL writer monitor owns every read and write.
    /// </summary>
    internal sealed class WalFileStream : FileStream
    {
        private WalFileWrite _io;

        internal WalFileStream(string path, FileMode mode, FileAccess access, FileShare share, int bufferSize, FileOptions options)
            : base(path, mode, access, share, bufferSize, options | FileOptions.Asynchronous)
        {
        }

        private WalFileWrite IO => _io ??= new WalFileWrite(this);

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            var position = this.Position;
            var read = this.IO.Read(buffer, offset, count, position);
            if (read != 0) this.Position = position + read;
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            if (count != 0) this.IO.Write(buffer, offset, count);
        }

        public override int ReadByte()
        {
            var one = new byte[1];
            return this.Read(one, 0, 1) == 0 ? -1 : one[0];
        }

        public override void WriteByte(byte value) => this.Write(new[] { value }, 0, 1);

        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            finally { if (disposing) _io?.Dispose(); }
        }
    }
}
#endif
