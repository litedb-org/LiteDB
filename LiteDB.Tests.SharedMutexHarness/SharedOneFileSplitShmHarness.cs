using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;

/// <summary>
/// B1-14-1: a process that reaches the common data file and WAL through its own coordination
/// file, as a per-container or per-mount-namespace bind mount of <c>-shm</c> would give it.
/// args[4] is "split" (redirect this process's <c>-shm</c>) or "same" (positive control).
/// </summary>
internal static class SharedOneFileSplitShmHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "split-shm-open" && mode != "split-shm-hold") return false;
        if (args[4] == "split") SharedMemoryAuthority.CoordinationPath = path => path + "-shm-other-namespace";
        else if (args[4] != "same") throw new ArgumentException("split or same", nameof(args));
        SharedEngine engine = null;
        try
        {
            engine = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true, SharedLinger = 0 });
            // The authority may attach lazily: the first query is part of opening.
            var ids = new List<int>();
            using (var reader = engine.Query("docs", new Query()))
                while (reader.Read()) ids.Add(reader.Current["_id"].AsInt32);
            Console.WriteLine("opened " + string.Join(",", ids.OrderBy(id => id)));
            if (mode == "split-shm-hold") Console.ReadLine();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            var messages = new List<string>();
            for (var current = error; current != null; current = current.InnerException) messages.Add(current.Message);
            Console.WriteLine("refused: " + string.Join(" | ", messages).Replace('\n', ' ').Replace('\r', ' '));
        }
        finally { engine?.Dispose(); }
        Console.WriteLine("done");
        return true;
    }
}
