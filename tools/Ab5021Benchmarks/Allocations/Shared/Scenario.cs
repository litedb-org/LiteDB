namespace AllocationReport;

/// <summary>
/// One allocation scenario. <see cref="Prepare"/> runs outside the measured window and receives a
/// slot: 0 is the warmup, 1..runs the measured windows, later slots the traced executions. Write
/// scenarios use the slot to address disjoint documents. The slots walk different parts of the index, so their
/// windows differ, but the same slot is the same work in every process and library build.
/// </summary>
internal sealed class Scenario
{
    public Scenario(string api, string entity, string name, int ops, int docsPerOp, Action execute)
    {
        Api = api;
        Entity = entity;
        Name = name;
        Ops = ops;
        DocsPerOp = docsPerOp;
        Execute = execute;
    }

    public string Api { get; }
    public string Entity { get; }
    public string Name { get; }

    /// <summary>Operations per execution (the divisor for bytes/op).</summary>
    public int Ops { get; }

    /// <summary>Documents read or written by one operation (the divisor for bytes/document).</summary>
    public int DocsPerOp { get; }

    public Action<int> Prepare { get; init; } = _ => { };
    public Action Execute { get; }

    /// <summary>The scenario consumes its slot: it cannot be executed twice after one Prepare.</summary>
    public bool Writes { get; init; }

    public string Key => $"{Api}/{Entity}/{Name}";
}

internal sealed record ScenarioResult(string api, string entity, string scenario, int ops, int docsPerOp,
    List<RunSample> runs, double threadBytesPerOp, double processBytesPerOp);

/// <param name="ops">Operations in all traced executions together.</param>
/// <param name="files">One session per write slot; a single session for reads.</param>
internal sealed record TraceEntry(string api, string entity, string scenario, int ops, int docsPerOp, List<string> files);

/// <summary>Raised when a scenario returns a wrong result; a broken workload is never reported.</summary>
internal static class Check
{
    public static void That(bool condition, string what)
    {
        if (!condition) throw new InvalidOperationException("Workload check failed: " + what);
    }
}
