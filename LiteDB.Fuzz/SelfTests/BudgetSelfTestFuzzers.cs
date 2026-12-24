namespace LiteDB.Fuzz.SelfTests;

/// <summary>
/// Fails at the first step from <see cref="FailingStep"/> on whose drawn bytes start below 64, after slow
/// steps, so its minimization runs long enough for a test to stop it with the artifact budget (#3032
/// review D1). The failing step depends on the recorded input, so only that input replays it.
/// </summary>
internal sealed class BudgetFailureSelfTestFuzzer : IFuzzTarget
{
    internal const string TargetName = "budget-failure-selftest";
    internal const int FailingStep = 8;
    public string Name => TargetName;
    public string Description => "Fails at a fixed step after slow steps (self-test only).";

    public Task RunAsync(FuzzContext context)
    {
        var bytes = new byte[4096];
        // Scratch that makes this the largest run under a test's small budget, so it is the budget's victim.
        File.WriteAllBytes(context.RegisterFile(Path.Combine(context.DirectoryPath, "scratch.db")), new byte[768 * 1024]);
        while (context.Next())
        {
            context.Random.NextBytes(bytes);
            context.Trace("step", bytes[0]);
            Thread.Sleep(400);
            context.Check(context.Steps < FailingStep || bytes[0] >= 64, "Budget self-test failure reached.");
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Writes a scratch database for a real process-level artifact-budget test: an even seed grows it every
/// step without bound, an odd seed stops at <see cref="BoundedBytes"/>, within any run's scratch allowance.
/// </summary>
internal sealed class BudgetFillerSelfTestFuzzer : IFuzzTarget
{
    internal const string TargetName = "budget-filler-selftest";
    internal const int BoundedBytes = 512 * 1024;
    private const int Chunk = 256 * 1024;
    public string Name => TargetName;
    public string Description => "Grows a scratch file, unbounded for even seeds (self-test only).";

    public Task RunAsync(FuzzContext context)
    {
        var file = context.RegisterFile(Path.Combine(context.DirectoryPath, "filler.db"));
        var unbounded = context.Seed % 2 == 0;
        var chunk = new byte[Chunk];
        while (context.Next())
        {
            var length = File.Exists(file) ? new FileInfo(file).Length : 0;
            if (unbounded || length + Chunk <= BoundedBytes)
            {
                using var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                stream.Write(chunk);
            }
            Thread.Sleep(50);
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Writes more than any test's budget at once, then stays alive with a heartbeat until the runner stops it. If
/// the runner does not, it writes <see cref="NotStoppedFile"/> and ends like a passed run.
/// </summary>
internal sealed class BudgetLiveSelfTestFuzzer : IFuzzTarget
{
    internal const string TargetName = "budget-live-selftest";
    internal const string NotStoppedFile = "not-stopped.txt";
    public string Name => TargetName;
    public string Description => "Stays alive over the artifact budget until it is stopped (self-test only).";

    public Task RunAsync(FuzzContext context)
    {
        if (!context.Next()) return Task.CompletedTask;
        File.WriteAllBytes(context.RegisterFile(Path.Combine(context.DirectoryPath, "filler.db")),
            new byte[4 * FuzzProcessRunner.MaxParallelism * 1024 * 1024]);
        var fallback = System.Diagnostics.Stopwatch.StartNew();
        while (fallback.Elapsed < TimeSpan.FromSeconds(60))
        {
            context.PulseHeartbeat();
            Thread.Sleep(100);
        }
        File.WriteAllText(Path.Combine(context.DirectoryPath, NotStoppedFile), "");
        return Task.CompletedTask;
    }
}

/// <summary>
/// Stops making progress on its first step (a hang): writes some scratch data, then blocks without a
/// heartbeat, so a test can put the budget under pressure while the run is silent (#3032 review F3).
/// </summary>
internal sealed class BudgetHangSelfTestFuzzer : IFuzzTarget
{
    internal const string TargetName = "budget-hang-selftest";
    public string Name => TargetName;
    public string Description => "Hangs on its first step (self-test only).";

    public Task RunAsync(FuzzContext context)
    {
        if (!context.Next()) return Task.CompletedTask;
        File.WriteAllBytes(context.RegisterFile(Path.Combine(context.DirectoryPath, "scratch.db")), new byte[256 * 1024]);
        Thread.Sleep(Timeout.Infinite);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Fails after its last step once it ran at least <see cref="ShortestFailingCount"/> steps, so every prefix
/// from that count on reproduces: minimization runs several reproducing trials (#3032 review).
/// </summary>
internal sealed class MinimizationSelfTestFuzzer : IFuzzTarget
{
    internal const string TargetName = "minimization-selftest";
    internal const int ShortestFailingCount = 3;
    public string Name => TargetName;
    public string Description => "Fails at the end of any run of three or more steps (self-test only).";

    public Task RunAsync(FuzzContext context)
    {
        while (context.Next()) context.Trace("step", context.Random.Next());
        context.Check(context.Steps < ShortestFailingCount, "Minimization self-test failure reached.");
        return Task.CompletedTask;
    }
}
