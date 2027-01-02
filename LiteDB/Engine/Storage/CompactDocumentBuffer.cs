using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace LiteDB.Engine
{
    /// <summary>
    /// The rented buffer of one encoded document. The writer owns it while encoding and the write plan
    /// afterwards; whoever owns it disposes it, once the pages hold the bytes or the write has failed.
    /// </summary>
    internal sealed class CompactDocumentBuffer : IDisposable
    {
        private byte[] _bytes;

        internal CompactDocumentBuffer(int capacity) => _bytes = Rent(capacity);

        internal int Length { get; private set; }

        internal byte[] ToArray() => _bytes.AsSpan(0, Length).ToArray();

        internal void CopyTo(BufferWriter writer) => writer.Write(_bytes, 0, Length);

        /// <summary>Start over. The old content is cleared, because only bytes in use are cleared on return.</summary>
        internal void Reset()
        {
            Array.Clear(_bytes, 0, Length);
            Length = 0;
        }

        /// <summary>Extend the buffer by uninitialized bytes, which the caller must fill before the next write.</summary>
        internal Span<byte> Reserve(int count)
        {
            var required = checked(Length + count);
            if (required > _bytes.Length)
            {
                var larger = Rent(Math.Max(required, checked(_bytes.Length * 2)));
                Buffer.BlockCopy(_bytes, 0, larger, 0, Length);
                Return(_bytes, Length);
                _bytes = larger;
            }
            var span = _bytes.AsSpan(Length, count);
            Length = required;
            return span;
        }

        internal void Write(byte value) => Reserve(1)[0] = value;
        internal void Write(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Reserve(2), value);
        internal void Write(int value) => BinaryPrimitives.WriteInt32LittleEndian(Reserve(4), value);
        internal void Write(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Reserve(4), value);
        internal void Write(long value) => BinaryPrimitives.WriteInt64LittleEndian(Reserve(8), value);
        internal void Write(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Reserve(8), value);
        internal void Write(double value) => Write(BitConverter.DoubleToInt64Bits(value));
        internal void Write(byte[] value) => value.AsSpan().CopyTo(Reserve(value.Length));
        internal void Write(float[] value) => MemoryMarshal.AsBytes(value.AsSpan()).CopyTo(Reserve(checked(value.Length * 4)));

        /// <summary>Write text whose UTF-8 length was already computed.</summary>
        internal void Write(string value, int byteCount)
        {
            var start = Length;
            Reserve(byteCount);
            StorageSchema.Utf8.GetBytes(value, 0, value.Length, _bytes, start);
        }

        internal void Overwrite(int position, int value) =>
            BinaryPrimitives.WriteInt32LittleEndian(_bytes.AsSpan(position, 4), value);

        public void Dispose()
        {
            var bytes = _bytes;
            if (bytes == null) return;
            _bytes = null;
            Return(bytes, Length);
        }

        private static byte[] Rent(int capacity)
        {
            var bytes = ArrayPool<byte>.Shared.Rent(capacity);
#if DEBUG || TESTING
            Outstanding++;
#endif
            return bytes;
        }

        private static void Return(byte[] bytes, int used)
        {
#if DEBUG || TESTING
            Outstanding--;
#endif
            // Document content must not stay in the shared pool.
            Array.Clear(bytes, 0, used);
            ArrayPool<byte>.Shared.Return(bytes);
        }

#if DEBUG || TESTING
        /// <summary>Rented minus returned arrays on this thread; encoding and writing are synchronous.</summary>
        [ThreadStatic] internal static int Outstanding;
#endif
    }
}
