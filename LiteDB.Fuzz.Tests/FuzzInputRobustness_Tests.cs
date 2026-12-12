using System.Buffers.Binary;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// The recorder and termination reporting under concurrency, kills and hostile inputs (#3032 review).
/// </summary>
public sealed class FuzzInputRobustness_Tests
{
    private const int Seed = 3032;

    [Fact]
    public void Overlapping_draws_from_two_threads_fail_loudly()
    {
        using var directory = new ScratchDirectory();
        using var random = new FuzzInputRandom(Seed, Path.Combine(directory.Path, "input.bin"), null);
        var bulk = new byte[1024 * 1024];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Exception observed = null;
        var drawers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            try
            {
                while (!stop.IsCancellationRequested) random.NextBytes(new byte[bulk.Length]);
            }
            catch (InvalidOperationException error)
            {
                Interlocked.CompareExchange(ref observed, error, null);
                stop.Cancel();
            }
        })).ToArray();
        Task.WaitAll(drawers);

        Assert.NotNull(observed);
        Assert.Contains("at once", observed.Message);
    }

    [Fact]
    public async Task Sequential_draws_from_different_threads_are_allowed()
    {
        using var directory = new ScratchDirectory();
        using var random = new FuzzInputRandom(Seed, Path.Combine(directory.Path, "input.bin"), null);
        for (var i = 0; i < 20; i++)
        {
            await Task.Run(() => random.NextBytes(new byte[64]));
            await Task.Yield();
            random.Next();
        }
        Assert.Equal(20 * (64 + 1) * sizeof(uint), random.Position);
    }

    [Fact]
    public void A_flush_racing_draws_never_leaves_a_returned_word_outside_the_recording()
    {
        // The deadline watchdog flushes (through Hash) while the operation thread may still draw. At every
        // instant after a flush, the file must cover every word a draw has already returned.
        using var directory = new ScratchDirectory();
        var path = Path.Combine(directory.Path, "input.bin");
        using var random = new FuzzInputRandom(Seed, path, null);
        long returned = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var drawer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                random.Next();
                Volatile.Write(ref returned, random.Position / sizeof(uint));
            }
        });
        string violation = null;
        var flushes = 0;
        while (!stop.IsCancellationRequested && violation == null)
        {
            random.Flush();
            flushes++;
            var covered = Volatile.Read(ref returned);
            var stored = FuzzInputFormat.LogicalLength(path) / sizeof(uint);
            if (stored < covered) violation = $"stored {stored} words after a draw returned word {covered} (flush {flushes})";
        }
        stop.Cancel();
        drawer.Wait();
        Assert.Null(violation);
    }

    [Fact]
    public void The_step_offset_a_novelty_needs_survives_a_killed_child()
    {
        using var directory = new ScratchDirectory();
        var run = Path.Combine(directory.Path, "run");
        using var context = new FuzzContext("offsets-probe", 1, 100, null, run);
        for (var step = 1; step <= 4; step++)
        {
            context.Next();
            context.Random.NextBytes(new byte[10]);
            if (step == 2) context.ObserveNovelty("probe", step);
        }

        // Not disposed, as after a kill: the entry for step 3, where the step-2 novelty's prefix ends, is on disk.
        using var offsets = new FileStream(Path.Combine(run, FuzzArtifacts.InputOffsetsFile), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        Assert.True(offsets.Length >= 3 * sizeof(long), $"{offsets.Length} bytes of offsets on disk");
        using var reader = new BinaryReader(offsets);
        offsets.Position = 2 * sizeof(long);
        Assert.Equal(2 * 10 * sizeof(uint), reader.ReadInt64());
    }

    [Fact]
    public async Task An_undecodable_input_still_gets_its_termination_recorded()
    {
        using var directory = new ScratchDirectory();
        var input = Path.Combine(directory.Path, "rejected.bin");
        using (var stream = File.Create(input))
        {
            FuzzInputFormat.WriteHeader(stream);
            var record = new byte[FuzzInputFormat.RecordSize];
            BinaryPrimitives.WriteUInt32LittleEndian(record, 7);
            stream.Write(record);
        }
        var run = Path.Combine(directory.Path, "run");

        await FuzzArtifacts.WriteAbnormalTerminationAsync(run, "value", 1, 3, DateTimeOffset.UtcNow, 134, false,
            "out", "err", input);

        var replay = FuzzArtifacts.ReadReplay(Path.Combine(run, "replay.json"));
        Assert.Equal("CHILD_EXIT_VALUE_134", replay.FailureId);
        Assert.Equal("input.bin", replay.InputFile);
        Assert.Null(replay.InputHash);
        Assert.Equal(File.ReadAllBytes(input), File.ReadAllBytes(Path.Combine(run, "input.bin")));
        Assert.Contains("could not be decoded", File.ReadAllText(Path.Combine(run, "stderr.txt")));
    }

    [Theory]
    [InlineData(ulong.MaxValue, "could not be decoded")]
    [InlineData(1UL << 40, "was not hashed")]
    public async Task A_compact_input_declaring_a_huge_length_cannot_stall_termination_reporting(ulong words, string note)
    {
        using var directory = new ScratchDirectory();
        var input = Path.Combine(directory.Path, "huge.bin");
        using (var stream = File.Create(input))
        {
            FuzzInputFormat.WriteHeader(stream);
            FuzzInputFormat.WriteRun(stream, words, 1);
        }
        var run = Path.Combine(directory.Path, "run");

        var write = FuzzArtifacts.WriteAbnormalTerminationAsync(run, "value", 1, 3, DateTimeOffset.UtcNow, 134, false,
            "out", "err", input, hashLimit: TimeSpan.FromSeconds(1));
        Assert.Same(write, await Task.WhenAny(write, Task.Delay(TimeSpan.FromSeconds(60))));
        await write;

        var replay = FuzzArtifacts.ReadReplay(Path.Combine(run, "replay.json"));
        Assert.Null(replay.InputHash);
        Assert.Equal("input.bin", replay.InputFile);
        Assert.Contains(note, File.ReadAllText(Path.Combine(run, "stderr.txt")));
    }
}
