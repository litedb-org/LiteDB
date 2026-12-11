using System.Security.Cryptography;

namespace LiteDB.Fuzz;

/// <summary>
/// Versioned byte-input adapter. Generated runs record every random word they draw, while
/// replay runs consume those words instead of regenerating them from a seed.
/// This keeps old cases stable when generators change and gives mutational
/// fuzzers a simple binary input format.
/// New recordings use the compact version 2 encoding of <see cref="FuzzInputFormat"/>: the drawn words
/// are one xorshift32 run, so the file stores the run's first word and length instead of 4 bytes per
/// draw (a <c>NextBytes</c> call draws one word per output byte). Replay reads both encodings; offsets
/// and hashes are defined on the decoded word stream and equal those of a version 1 recording.
/// </summary>
internal sealed class FuzzInputRandom : Random, IDisposable
{
    private const uint NonZeroSeed = 0x6d2b79f5;

    /// <summary>
    /// A recording's stored length runs this many words ahead of its draws, so a process killed
    /// between updates still leaves every drawn word replayable; a flush stores the exact length.
    /// </summary>
    internal const ulong ReservedWords = 64 * 1024;

    private const long CountOffset = FuzzInputFormat.HeaderSize + sizeof(uint);
    private readonly object _sync = new();
    private readonly FileStream _stream;
    private readonly BinaryReader _legacyReader;
    private readonly IReadOnlyList<(ulong Count, uint First)> _runs;
    private readonly bool _recording;
    private uint _state;
    private ulong _words;
    private ulong _storedWords;
    private int _runIndex;
    private ulong _runRemaining;
    private uint _runNext;
    private readonly Action _progress;
    private string _hash;
    private ulong _hashWords = ulong.MaxValue;
    private int _drawing;

    /// <param name="progress">Called while a long recording is hashed, so a watchdog sees progress.</param>
    internal FuzzInputRandom(int seed, string outputPath, string replayPath, Action progress = null)
    {
        OutputPath = outputPath;
        _progress = progress;
        _state = unchecked((uint)seed);
        if (_state == 0) _state = NonZeroSeed;
        if (replayPath == null)
        {
            _recording = true;
            _stream = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            FuzzInputFormat.WriteHeader(_stream);
            FuzzInputFormat.WriteRun(_stream, 0, FuzzInputFormat.Next(_state));
            _stream.Flush();
        }
        else
        {
            if (!string.Equals(Path.GetFullPath(replayPath), Path.GetFullPath(outputPath), StringComparison.Ordinal))
                File.Copy(replayPath, outputPath, true);
            _stream = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (FuzzInputFormat.IsCompact(_stream)) _runs = FuzzInputFormat.ReadRuns(_stream);
            else
            {
                _stream.Position = 0;
                _legacyReader = new BinaryReader(_stream);
            }
            ReplayPath = outputPath;
        }
    }

    internal string OutputPath { get; }
    internal string ReplayPath { get; }

    /// <summary>Offset of the next draw in the decoded word stream (a version 1 file offset).</summary>
    internal long Position => checked((long)Volatile.Read(ref _words) * sizeof(uint));

    /// <summary>Store the exact recorded length so readers (minimization, replay) see every draw.</summary>
    internal void Flush()
    {
        if (!_recording) return;
        lock (_sync) StoreLength(Volatile.Read(ref _words));
    }

    internal string Hash()
    {
        Flush();
        var words = Volatile.Read(ref _words);
        lock (_sync)
        {
            // A replay hashes its whole input file, which does not change; a recording hashes what it drew.
            if (_hash != null && (!_recording || _hashWords == words)) return _hash;
            _hash = FuzzInputFormat.Hash(ReplayPath ?? OutputPath, _progress);
            _hashWords = words;
            return _hash;
        }
    }

    public override int Next()
    {
        using var draw = BeginDraw();
        return (int)(NextUInt32() % int.MaxValue);
    }

    public override int Next(int maxValue)
    {
        if (maxValue < 0) throw new ArgumentOutOfRangeException(nameof(maxValue));
        using var draw = BeginDraw();
        return maxValue == 0 ? 0 : (int)(NextUInt32() % (uint)maxValue);
    }

    public override int Next(int minValue, int maxValue)
    {
        if (minValue > maxValue) throw new ArgumentOutOfRangeException(nameof(minValue));
        using var draw = BeginDraw();
        var range = (ulong)((long)maxValue - minValue);
        return range == 0 ? minValue : (int)(minValue + (long)(NextUInt32() % range));
    }

    public override void NextBytes(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        using var draw = BeginDraw();
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)NextUInt32();
    }

    public override void NextBytes(Span<byte> buffer)
    {
        using var draw = BeginDraw();
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)NextUInt32();
    }

    public override long NextInt64()
    {
        using var draw = BeginDraw();
        return (long)(NextUInt64() & long.MaxValue);
    }

    public override long NextInt64(long maxValue)
    {
        if (maxValue < 0) throw new ArgumentOutOfRangeException(nameof(maxValue));
        using var draw = BeginDraw();
        return maxValue == 0 ? 0 : (long)(NextUInt64() % (ulong)maxValue);
    }

    public override long NextInt64(long minValue, long maxValue)
    {
        if (minValue > maxValue) throw new ArgumentOutOfRangeException(nameof(minValue));
        using var draw = BeginDraw();
        var range = (ulong)(maxValue - minValue);
        return range == 0 ? minValue : minValue + (long)(NextUInt64() % range);
    }

    protected override double Sample()
    {
        using var draw = BeginDraw();
        return NextUInt32() / ((double)uint.MaxValue + 1);
    }

    /// <summary>
    /// Version 2 records only how many words were drawn, assuming they form one xorshift chain. Two threads
    /// drawing at once would break that silently (version 1 recorded whatever interleaving happened), so an
    /// overlapping draw throws instead. Sequential draws from different threads (after an await) are fine.
    /// </summary>
    private DrawScope BeginDraw()
    {
        if (Interlocked.Exchange(ref _drawing, 1) != 0)
            throw new InvalidOperationException(
                "Two threads drew from the fuzz input at once; recorded input requires serialized draws.");
        return new DrawScope(this);
    }

    private readonly struct DrawScope : IDisposable
    {
        private readonly FuzzInputRandom _owner;
        internal DrawScope(FuzzInputRandom owner) => _owner = owner;
        public void Dispose() => Volatile.Write(ref _owner._drawing, 0);
    }

    public void Dispose()
    {
        if (_recording)
        {
            try { Flush(); }
            catch (ObjectDisposedException) { }
        }
        _legacyReader?.Dispose();
        _stream.Dispose();
    }

    private uint NextUInt32()
    {
        if (!_recording) return NextRecordedUInt32();

        var value = FuzzInputFormat.Next(_state);
        _state = value;
        // The file must cover this draw before the caller can act on it.
        if (_words >= Volatile.Read(ref _storedWords)) Reserve(_words + ReservedWords);
        Volatile.Write(ref _words, _words + 1);
        return value;
    }

    private uint NextRecordedUInt32()
    {
        if (_legacyReader != null)
        {
            if (_stream.Position + sizeof(uint) > _stream.Length) throw Exhausted();
            _words++;
            return _legacyReader.ReadUInt32();
        }

        while (_runRemaining == 0)
        {
            if (_runIndex == _runs.Count) throw Exhausted();
            (_runRemaining, _runNext) = _runs[_runIndex++];
        }
        var value = _runNext;
        _runNext = FuzzInputFormat.Next(value);
        _runRemaining--;
        _words++;
        return value;
    }

    private void Reserve(ulong words)
    {
        lock (_sync)
        {
            if (words > _storedWords) StoreLength(words);
        }
    }

    private void StoreLength(ulong words)
    {
        Span<byte> count = stackalloc byte[sizeof(ulong)];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(count, words);
        _stream.Position = CountOffset;
        _stream.Write(count);
        _stream.Flush();
        Volatile.Write(ref _storedWords, words);
    }

    private static InvalidDataException Exhausted() =>
        new("Recorded fuzz input was exhausted; the generator's input contract changed.");

    private ulong NextUInt64() => ((ulong)NextUInt32() << 32) | NextUInt32();
}
