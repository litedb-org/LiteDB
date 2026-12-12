using System.Buffers.Binary;
using System.Security.Cryptography;

namespace LiteDB.Fuzz;

/// <summary>
/// On-disk encodings of the fuzz input stream. Every encoding decodes to the same logical stream:
/// a sequence of little-endian 32-bit words, one per draw (a <c>NextBytes</c> call draws one word per
/// output byte). Offsets in <c>input-offsets.jsonl</c> and the recorded <c>inputHash</c> are defined on
/// that logical stream, so they are identical for every encoding of the same draws.
/// <list type="bullet">
/// <item>Version 1 (legacy, no header): the logical stream itself. Its logical hash is the file's SHA-256.</item>
/// <item>Version 2: the 8-byte <see cref="Magic"/>, then 16-byte records <c>[u32 kind=1][u64 count][u32 first]</c>,
/// each meaning <c>count</c> consecutive xorshift32 words starting with <c>first</c>. A generated run is one
/// such record, because every recorded word is the generator's next output.</item>
/// </list>
/// Version 1 files stay readable forever; the magic cannot begin any version 1 recording a seed produced
/// (see <see cref="Next"/> and the format tests).
/// </summary>
internal static class FuzzInputFormat
{
    internal const int HeaderSize = 8;
    internal const int RecordSize = 16;
    internal const uint XorShiftRunRecord = 1;
    private const ulong MaximumWords = long.MaxValue / sizeof(uint);

    // "LDBFUZ", then format version 2 as a little-endian 16-bit value.
    private static readonly byte[] MagicBytes = { 0x4C, 0x44, 0x42, 0x46, 0x55, 0x5A, 0x02, 0x00 };

    internal static ReadOnlySpan<byte> Magic => MagicBytes;

    /// <summary>The recorder's generator: xorshift32 (13, 17, 5). Version 2 pins it.</summary>
    internal static uint Next(uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return state;
    }

    internal static bool IsCompact(Stream stream)
    {
        if (stream.Length < HeaderSize) return false;
        var position = stream.Position;
        Span<byte> header = stackalloc byte[HeaderSize];
        stream.Position = 0;
        stream.ReadExactly(header);
        stream.Position = position;
        return header.SequenceEqual(Magic);
    }

    /// <summary>The version 2 runs of a compact file, validated. A trailing partial record is ignored.</summary>
    internal static IReadOnlyList<(ulong Count, uint First)> ReadRuns(Stream stream)
    {
        var runs = new List<(ulong, uint)>();
        ulong total = 0;
        Span<byte> record = stackalloc byte[RecordSize];
        stream.Position = HeaderSize;
        while (stream.Length - stream.Position >= RecordSize)
        {
            stream.ReadExactly(record);
            var kind = BinaryPrimitives.ReadUInt32LittleEndian(record);
            var count = BinaryPrimitives.ReadUInt64LittleEndian(record[4..]);
            var first = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
            if (kind != XorShiftRunRecord)
                throw new InvalidDataException($"Unsupported fuzz input record kind {kind}.");
            if (count != 0 && first == 0)
                throw new InvalidDataException("A fuzz input run cannot start with a zero xorshift word.");
            // Offsets and lengths are signed 64-bit byte counts; no recording can declare more.
            if (count > MaximumWords - total)
                throw new InvalidDataException("A fuzz input declares more words than a recording can hold.");
            total += count;
            if (count != 0) runs.Add((count, first));
        }
        return runs;
    }

    internal static void WriteHeader(Stream stream) => stream.Write(Magic);

    internal static void WriteRun(Stream stream, ulong count, uint first)
    {
        Span<byte> record = stackalloc byte[RecordSize];
        BinaryPrimitives.WriteUInt32LittleEndian(record, XorShiftRunRecord);
        BinaryPrimitives.WriteUInt64LittleEndian(record[4..], count);
        BinaryPrimitives.WriteUInt32LittleEndian(record[12..], first);
        stream.Write(record);
    }

    /// <summary>The logical stream's length in bytes (a version 1 file's length).</summary>
    internal static long LogicalLength(string path)
    {
        using var stream = OpenRead(path);
        if (!IsCompact(stream)) return stream.Length;
        ulong words = 0;
        foreach (var run in ReadRuns(stream)) words += run.Count;
        return checked((long)words * sizeof(uint));
    }

    /// <summary>
    /// SHA-256 of the logical stream; for a version 1 file, exactly the file's SHA-256. A compact file can
    /// decode to gigabytes, so <paramref name="progress"/> is called every few megabytes for the hang watchdog.
    /// </summary>
    internal static string Hash(string path, Action progress = null)
    {
        using var stream = OpenRead(path);
        if (!IsCompact(stream)) return Convert.ToHexString(SHA256.HashData(stream));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        foreach (var (count, first) in ReadRuns(stream))
        {
            var word = first;
            for (ulong produced = 0; produced < count;)
            {
                var length = 0;
                while (length < buffer.Length && produced < count)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(length), word);
                    length += sizeof(uint);
                    produced++;
                    word = Next(word);
                }
                hash.AppendData(buffer, 0, length);
                if ((produced & 0xFFFFF) == 0) progress?.Invoke();
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Copy the first <paramref name="logicalLength"/> bytes of the logical stream, keeping the source's
    /// encoding: a version 1 file is copied byte for byte, a version 2 file stays compact.
    /// </summary>
    internal static void CopyPrefix(string source, string destination, long logicalLength)
    {
        using var input = OpenRead(source);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        if (!IsCompact(input))
        {
            var buffer = new byte[81920];
            var remaining = Math.Min(logicalLength, input.Length);
            while (remaining > 0)
            {
                var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read == 0) throw new EndOfStreamException("Fuzz input ended before the retained prefix.");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
            return;
        }

        WriteHeader(output);
        var words = (ulong)Math.Max(0, logicalLength) / sizeof(uint);
        foreach (var (count, first) in ReadRuns(input))
        {
            if (words == 0) break;
            var take = Math.Min(words, count);
            WriteRun(output, take, first);
            words -= take;
        }
    }

    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
}
