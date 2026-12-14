#nullable enable
using LiteDB;

/// <summary>
/// How one configuration turns a timed request into LiteDB calls. Construction and <see cref="Prime"/>
/// are untimed: they open the connections a configuration retains for the whole loop.
/// </summary>
internal sealed class Requests : IDisposable
{
    internal static long OpenTicks, WorkTicks, DisposeTicks, PhaseCount;
    internal static void ResetPhases() { OpenTicks = WorkTicks = DisposeTicks = PhaseCount = 0; }
    internal static Dictionary<string, object> Phases()
    {
        double Ms(long ticks) => PhaseCount == 0 ? 0 : ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / PhaseCount;
        return new() { ["phaseOpenMs"] = Ms(OpenTicks), ["phaseWorkMs"] = Ms(WorkTicks), ["phaseDisposeMs"] = Ms(DisposeTicks), ["phaseCount"] = PhaseCount };
    }

    private readonly string _path;
    private readonly int _linger;
    private readonly bool _checkpoint;
    private readonly LiteDatabase?[] _held;
    private readonly Func<LiteDatabase, int, int, bool> _work;
    private readonly Func<string, int, string?, LiteDatabase> _open;

    internal Requests(string path, string config, int linger, Func<LiteDatabase, int, int, bool> work,
        Func<string, int, string?, LiteDatabase> open)
    {
        // v5, linger<ms>: open, work, dispose per request.
        // anchor: one retained LiteDatabase. siblings: two, request i uses i mod 2, so every write moves tenure
        // between them (core close and reopen). "-ckpt": Checkpoint() after each request that wrote.
        var held = config switch
        {
            "v5" => 0,
            _ when config.StartsWith("linger") => 0,
            "anchor" or "anchor-ckpt" => 1,
            "siblings" or "siblings-ckpt" => 2,
            _ => throw new ArgumentException("config " + config)
        };
        _path = path;
        _linger = linger;
        _checkpoint = config.EndsWith("-ckpt");
        _work = work;
        _open = open;
        _held = Enumerable.Range(0, held).Select(_ => open(path, linger, null)).ToArray();
    }

    internal void Prime()
    {
        foreach (var db in _held)
            if (db!.GetCollection("docs").FindById(1) == null) throw new InvalidOperationException("prime read");
    }

    internal void Run(int slot, int iteration)
    {
        if (_held.Length == 0)
        {
            // Phase breakdown (S8 macOS repeat): construction (attach or adopt), the work, Dispose (close or park).
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var db = _open(_path, _linger, null);
            var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            try { _work(db, slot, iteration); }
            finally
            {
                var t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                db.Dispose();
                var t3 = System.Diagnostics.Stopwatch.GetTimestamp();
                Interlocked.Add(ref OpenTicks, t1 - t0);
                Interlocked.Add(ref WorkTicks, t2 - t1);
                Interlocked.Add(ref DisposeTicks, t3 - t2);
                Interlocked.Increment(ref PhaseCount);
            }
            return;
        }
        var retained = _held[iteration % _held.Length]!;
        if (_work(retained, slot, iteration) && _checkpoint) retained.Checkpoint();
    }

    public void Dispose()
    {
        foreach (var db in _held) db?.Dispose();
        Array.Clear(_held);
    }
}
