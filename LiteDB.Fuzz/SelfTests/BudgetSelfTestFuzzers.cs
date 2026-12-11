namespace LiteDB.Fuzz.SelfTests;

/// <summary>
/// Fails deterministically at step <see cref="FailingStep"/> after slow, input-drawing steps, so its
/// minimization runs long enough for a test to stop it with the artifact budget (#3032 review D1).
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
        while (context.Next())
        {
            context.Random.NextBytes(bytes);
            context.Trace("step", bytes[0]);
            Thread.Sleep(400);
            context.Check(context.Steps < FailingStep, "Budget self-test failure reached.");
        }
        return Task.CompletedTask;
    }
}
