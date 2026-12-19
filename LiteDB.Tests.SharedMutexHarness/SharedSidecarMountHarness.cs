using LiteDB;
using LiteDB.Client.Shared;
using LiteDB.Engine;

/// <summary>
/// B1-14-1 follow-up: a process whose own view of a sidecar (args[4]: "-shm", "-log" for the WAL
/// <c>name-log.ext</c>, "-lock" or "none") is a separate file mount, as a per-container file bind would make it
/// (<see cref="DatabaseMountIdentity.FileMountOverride"/>). "sidecar-mount-open" opens with the
/// mount in place; "sidecar-mount-late-log" attaches first and only then sees its WAL as a mount
/// when it creates the WAL for a write.
/// </summary>
internal static class SharedSidecarMountHarness
{
    internal static bool TryRun(string mode, string filename, string[] args)
    {
        if (mode != "sidecar-mount-open" && mode != "sidecar-mount-late-log") return false;
        var late = mode == "sidecar-mount-late-log";
        var mounted = late ? "-log" : args[4];
        var target = mounted == "-log" ? FileHelper.GetLogFile(filename) : filename + mounted;
        Func<string, bool?> forced = path => mounted != "none" && path == target ? true : (bool?)null;
        if (!late) DatabaseMountIdentity.FileMountOverride = forced;
        SharedEngine engine = null;
        try
        {
            engine = new SharedEngine(new EngineSettings { Filename = filename, SharedOneFile = true, SharedLinger = 0 });
            var ids = new List<int>();
            using (var reader = engine.Query("docs", new Query()))
                while (reader.Read()) ids.Add(reader.Current["_id"].AsInt32);
            if (late)
            {
                Console.WriteLine("attached " + string.Join(",", ids.OrderBy(id => id)) + " wal=" + File.Exists(FileHelper.GetLogFile(filename)));
                DatabaseMountIdentity.FileMountOverride = forced;
                engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 9 } }, BsonAutoId.Int32);
                Console.WriteLine("inserted");
            }
            else Console.WriteLine("opened " + string.Join(",", ids.OrderBy(id => id)));
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            var messages = new List<string>();
            for (var current = error; current != null; current = current.InnerException) messages.Add(current.Message);
            Console.WriteLine("refused: " + string.Join(" | ", messages).Replace('\n', ' ').Replace('\r', ' '));
        }
        finally
        {
            DatabaseMountIdentity.FileMountOverride = null;
            try { engine?.Dispose(); } catch (Exception error) { Console.Error.WriteLine("dispose: " + error); }
        }
        Console.WriteLine("done");
        return true;
    }
}
