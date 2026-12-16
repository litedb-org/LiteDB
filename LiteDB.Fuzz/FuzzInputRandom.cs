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
    private bool _stepsEnded;
    private uint _last;
    private ulong _tailWords;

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

    /// <summary>Words a replay generated after its recording ran out once the step loop had ended.</summary>
    internal ulong TailWords => _tailWords;

    /// <summary>
    /// The step loop has ended (<see cref="FuzzContext.Next"/> returned false). A retained prefix stores
    /// the words up to the start of the step after its last one, so draws a target makes after its loop
    /// (final validation) can run past it (#3172). From here on, an exhausted replay continues the
    /// xorshift chain from its last word instead of failing; exhaustion inside a step still fails.
    /// </summary>
    internal void EndSteps() => _stepsEnded = true;

    /// <summary>Offset of the next draw in the decoded word stream (a version 1 file offset).</summary>
    internal long Position => checked((long)Volatile.Read(ref _words) * sizeof(uint));

    /// <summary>Store the exact recorded length so readers (minimization, replay) see every draw.</summary>
    internal void Flush()
    {
        if (!_recording) return;
        lock (_sync) StoreExactLength();
    }

    internal string Hash()
    {
        lock (_sync)
        {
            // A replay hashes its whole input file, which does not change.
            if (!_recording) return _hash ??= FuzzInputFormat.Hash(ReplayPath, _progress);
            // A recording hashes exactly what the file stores. Holding the lock keeps the file unchanged
            // while it is hashed: a draw beyond the stored length must reserve, which waits for the lock.
            var words = StoreExactLength();
            if (_hash != null && _hashWords == words) return _hash;
            _hash = FuzzInputFormat.Hash(OutputPath, _progress);
            _hashWords = words;
            return _hash;
        }
    }

    /// <summary>
    /// Store exactly the drawn length (under <c>_sync</c>). A draw publishes its new length and then reads
    /// the stored one; this stores and then re-reads the drawn length, with full fences on both sides, so
    /// a draw either is counted here or sees the lowered length and reserves before returning its words.
    /// </summary>
    private ulong StoreExactLength()
    {
        var words = Volatile.Read(ref _words);
        while (true)
        {
            StoreLength(words);
            Interlocked.MemoryBarrier();
            var drawn = Volatile.Read(ref _words);
            if (drawn == words) return words;
            words = drawn;
        }
    }

    public override int Next()
    {
        using var draw = BeginDraw();
        Claim(1);
        return (int)(NextUInt32() % int.MaxValue);
    }

    public override int Next(int maxValue)
    {
        if (maxValue < 0) throw new ArgumentOutOfRangeException(nameof(maxValue));
        using var draw = BeginDraw();
        if (maxValue == 0) return 0;
        Claim(1);
        return (int)(NextUInt32() % (uint)maxValue);
    }

    public override int Next(int minValue, int maxValue)
    {
        if (minValue > maxValue) throw new ArgumentOutOfRangeException(nameof(minValue));
        using var draw = BeginDraw();
        var range = (ulong)((long)maxValue - minValue);
        if (range == 0) return minValue;
        Claim(1);
        return (int)(minValue + (long)(NextUInt32() % range));
    }

    public override void NextBytes(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        using var draw = BeginDraw();
        Claim(buffer.Length);
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)NextUInt32();
    }

    public override void NextBytes(Span<byte> buffer)
    {
        using var draw = BeginDraw();
        Claim(buffer.Length);
        for (var i = 0; i < buffer.Length; i++) buffer[i] = (byte)NextUInt32();
    }

    public override long NextInt64()
    {
        using var draw = BeginDraw();
        Claim(2);
        return (long)(NextUInt64() & long.MaxValue);
    }

    public override long NextInt64(long maxValue)
    {
        if (maxValue < 0) throw new ArgumentOutOfRangeException(nameof(maxValue));
        using var draw = BeginDraw();
        if (maxValue == 0) return 0;
        Claim(2);
        return (long)(NextUInt64() % (ulong)maxValue);
    }

    public override long NextInt64(long minValue, long maxValue)
    {
        if (minValue > maxValue) throw new ArgumentOutOfRangeException(nameof(minValue));
        using var draw = BeginDraw();
        var range = (ulong)(maxValue - minValue);
        if (range == 0) return minValue;
        Claim(2);
        return minValue + (long)(NextUInt64() % range);
    }

    protected override double Sample()
    {
        using var draw = BeginDraw();
        Claim(1);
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
        return value;
    }

    /// <summary>
    /// Account for the <paramref name="words"/> a public draw is about to return, before computing them:
    /// publish the new length, then make sure the file covers it (see <see cref="StoreExactLength"/>).
    /// </summary>
    private void Claim(int words)
    {
        if (!_recording || words == 0) return;
        var end = _words + (ulong)words;
        Volatile.Write(ref _words, end);
        Interlocked.MemoryBarrier();
        if (end > Volatile.Read(ref _storedWords)) Reserve(end + ReservedWords);
    }

    private uint NextRecordedUInt32()
    {
        if (_legacyReader != null)
        {
            if (_stream.Position + sizeof(uint) > _stream.Length) return Tail();
            _words++;
            return _last = _legacyReader.ReadUInt32();
        }

        while (_runRemaining == 0)
        {
            if (_runIndex == _runs.Count) return Tail();
            (_runRemaining, _runNext) = _runs[_runIndex++];
        }
        var value = _runNext;
        _runNext = FuzzInputFormat.Next(value);
        _runRemaining--;
        _words++;
        return _last = value;
    }

    private uint Tail()
    {
        if (!_stepsEnded) throw Exhausted();
        // Deterministic: the same recording always continues with the same words.
        _last = FuzzInputFormat.Next(_last == 0 ? NonZeroSeed : _last);
        _tailWords++;
        _words++;
        return _last;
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
