using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics.Arm;
#endif

namespace LiteDB.Engine
{
    /// <summary>Castagnoli CRC, with a portable slicing-by-eight fallback.</summary>
    internal static class Crc32C
    {
        private static readonly uint[] Table = CreateTable();

#if NET8_0_OR_GREATER
        /// <summary>
        /// Bytes per lane of the interleaved loop. Three lanes of 2720 bytes cover 8160
        /// bytes: one round per page or WAL frame, with a short tail on the single lane.
        /// </summary>
        internal const int Lane = 2720;

        // Shift[j * 256 + b] = the CRC register (b << 8j) advanced over Lane zero bytes.
        // The register update is linear, so crc(A || B) = shift(crc(A), |B|) ^ crc(0, B).
        private static readonly uint[] Shift = CreateShift(Lane);

        // Page-sized loops are hot even during a short-lived engine open. Tier-0
        // span/helper calls otherwise make checksums expensive until the JIT tiers up.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        internal static uint Update(uint crc, byte[] bytes, int offset, int count)
        {
#if NET8_0_OR_GREATER
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            if ((uint)offset > (uint)bytes.Length || (uint)count > (uint)(bytes.Length - offset))
                throw new ArgumentOutOfRangeException(nameof(count));
            if (Sse42.X64.IsSupported || Crc32.Arm64.IsSupported)
            {
                // Bounds were checked once above; every read below stays inside [offset, offset + count).
                ref var data = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(bytes), offset);
                var sse = Sse42.X64.IsSupported;
                // The CRC instruction has a latency of about three cycles but issues every
                // cycle, so three independent lanes keep it busy. Lanes 1 and 2 start at
                // zero and are folded into lane 0 with the precomputed shift.
                while (count >= 3 * Lane)
                {
                    ulong a = crc, b = 0, c = 0;
                    ref var second = ref Unsafe.Add(ref data, Lane);
                    ref var third = ref Unsafe.Add(ref data, 2 * Lane);
                    if (sse)
                    {
                        for (var i = 0; i < Lane; i += 8)
                        {
                            a = Sse42.X64.Crc32(a, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref data, i)));
                            b = Sse42.X64.Crc32(b, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref second, i)));
                            c = Sse42.X64.Crc32(c, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref third, i)));
                        }
                    }
                    else
                    {
                        uint x = crc, y = 0, z = 0;
                        for (var i = 0; i < Lane; i += 8)
                        {
                            x = Crc32.Arm64.ComputeCrc32C(x, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref data, i)));
                            y = Crc32.Arm64.ComputeCrc32C(y, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref second, i)));
                            z = Crc32.Arm64.ComputeCrc32C(z, Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref third, i)));
                        }
                        a = x; b = y; c = z;
                    }
                    crc = ShiftLane(ShiftLane((uint)a) ^ (uint)b) ^ (uint)c;
                    data = ref Unsafe.Add(ref data, 3 * Lane);
                    count -= 3 * Lane;
                }
                if (sse)
                {
                    ulong wide = crc;
                    while (count >= 8)
                    {
                        wide = Sse42.X64.Crc32(wide, Unsafe.ReadUnaligned<ulong>(ref data));
                        data = ref Unsafe.Add(ref data, 8);
                        count -= 8;
                    }
                    crc = (uint)wide;
                    for (var i = 0; i < count; i++) crc = Sse42.Crc32(crc, Unsafe.Add(ref data, i));
                }
                else
                {
                    while (count >= 8)
                    {
                        crc = Crc32.Arm64.ComputeCrc32C(crc, Unsafe.ReadUnaligned<ulong>(ref data));
                        data = ref Unsafe.Add(ref data, 8);
                        count -= 8;
                    }
                    for (var i = 0; i < count; i++) crc = Crc32.ComputeCrc32C(crc, Unsafe.Add(ref data, i));
                }
                return crc;
            }
#endif
            return UpdatePortable(crc, bytes, offset, count);
        }

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ShiftLane(uint crc)
        {
            var shift = Shift;
            return shift[crc & 255] ^ shift[256 + ((crc >> 8) & 255)] ^
                shift[512 + ((crc >> 16) & 255)] ^ shift[768 + (crc >> 24)];
        }

        private static uint[] CreateShift(int length)
        {
            // Advance each of the 32 basis registers over the zero bytes, then combine
            // them per byte value: the shift is linear over GF(2).
            var zeros = new byte[length];
            var basis = new uint[32];
            for (var bit = 0; bit < 32; bit++) basis[bit] = UpdatePortable(1u << bit, zeros, 0, length);
            var table = new uint[4 * 256];
            for (var j = 0; j < 4; j++)
                for (var value = 0; value < 256; value++)
                {
                    uint result = 0;
                    for (var bit = 0; bit < 8; bit++)
                        if ((value & (1 << bit)) != 0) result ^= basis[8 * j + bit];
                    table[j * 256 + value] = result;
                }
            return table;
        }
#endif

#if NET8_0_OR_GREATER
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
#endif
        internal static uint UpdatePortable(uint crc, byte[] bytes, int offset, int count)
        {
            var end = offset + count;
            while (offset + 8 <= end)
            {
                var first = crc ^ BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
                var second = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
                crc = Table[1792 + (first & 255)] ^ Table[1536 + ((first >> 8) & 255)] ^
                    Table[1280 + ((first >> 16) & 255)] ^ Table[1024 + (first >> 24)] ^
                    Table[768 + (second & 255)] ^ Table[512 + ((second >> 8) & 255)] ^
                    Table[256 + ((second >> 16) & 255)] ^ Table[second >> 24];
                offset += 8;
            }
            while (offset < end) crc = Table[(crc ^ bytes[offset++]) & 255] ^ (crc >> 8);
            return crc;
        }

        private static uint[] CreateTable()
        {
            var table = new uint[8 * 256];
            for (uint i = 0; i < 256; i++)
            {
                var crc = i;
                for (var bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0x82F63B78u);
                table[i] = crc;
            }
            for (var i = 256; i < table.Length; i++)
            {
                var crc = table[i - 256];
                table[i] = table[crc & 255] ^ (crc >> 8);
            }
            return table;
        }
    }
}
