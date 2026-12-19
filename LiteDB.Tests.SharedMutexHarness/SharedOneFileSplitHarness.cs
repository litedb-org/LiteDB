using System.Reflection;
using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;

/// <summary>
/// One-file counterpart of the followup-split-* modes: processes whose named mutexes live in
/// different stores must still exclude each other through the Unix lock file, including the
/// mapped open's direct main acquisition (validation before the turnstile is ever used).
/// </summary>
internal static class SharedOneFileSplitHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode == "one-file-split-hold")
        {
            using var engine = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true });
            engine.BeginTrans();
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32);
            Console.WriteLine("ready");
            Console.ReadLine();
            engine.Commit();
            Console.WriteLine("done");
            return true;
        }
        if (mode == "one-file-split-probe")
        {
            // While another process holds the database mutex: is this process's named mutex the same
            // object? Opening a one-file engine here would itself wait for that holder.
            using var mutex = SharedMutexFactory.Create(SharedMutexNameFactory.Create(filename, SharedMutexNameStrategy.Default));
            var split = mutex.WaitOne(0);
            if (split) mutex.ReleaseMutex();
            Console.WriteLine(split ? "split" : "shared");
            Console.WriteLine("done");
            return true;
        }
        if (mode != "one-file-split-write" && mode != "one-file-split-read") return false;
        // Report finding the holder's lock file held (split stores), so the parent never mistakes
        // a slow start for exclusion. The first contested acquisition is the open's validation.
        var contended = 0;
        SharedLockFile.Contended = _ =>
        {
            if (Interlocked.Exchange(ref contended, 1) == 0) Console.WriteLine("contended");
        };
        var readOnly = mode == "one-file-split-read";
        Console.WriteLine("opening");
        using (var engine = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true, ReadOnly = readOnly }))
        {
            if (!readOnly) engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 3 } }, BsonAutoId.Int32);
            using var reader = engine.Query("docs", new Query());
            var ids = new List<int>();
            while (reader.Read()) ids.Add(reader.Current["_id"].AsInt32);
            Console.WriteLine(string.Join(",", ids.OrderBy(id => id)));
        }
        return true;
    }
}
