using System.Collections.Concurrent;
using System.Diagnostics;
using LiteDB;

// Many threads of one fresh process open Shared connections at once, each to
// its own database: the volume policy runs under that database's mutex, so only
// connections to different databases reach it concurrently. A connection's
// second operation attaches coordination, which is where the policy runs (every
// connection below reaches it: a write followed by reads).
// A process-global native race on this path kills the process, so the parent
// can only observe it from outside: a missing "done" line and a non-zero exit.
internal static class SharedConcurrentOpenHarness
{
    internal static bool TryRun(string mode, string directory, string[] args)
    {
        if (mode != "concurrent-open" && mode != "concurrent-mounts-control") return false;
        var shape = args[4].Split(':');
        var threads = int.Parse(shape[0]);
        var duration = TimeSpan.FromMilliseconds(int.Parse(shape[1]));
        Directory.CreateDirectory(directory);
        var files = Enumerable.Range(0, threads).Select(index => Path.Combine(directory, "t" + index + ".db")).ToArray();
        // Seed through Direct mode: it never runs the Shared volume policy, so the
        // threads below still make this process's first concurrent policy calls.
        foreach (var file in files)
            using (var seed = new LiteDatabase(new ConnectionString { Filename = file, Connection = ConnectionType.Direct }))
                seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
        using var start = new Barrier(threads);
        var failures = new ConcurrentQueue<Exception>();
        long operations = 0;
        var workers = Enumerable.Range(0, threads).Select(index => new Thread(() =>
        {
            try
            {
                start.SignalAndWait();
                var clock = Stopwatch.StartNew();
                do
                {
                    if (mode == "concurrent-open")
                    {
                        using var database = new LiteDatabase(new ConnectionString
                            { Filename = files[index], Connection = ConnectionType.Shared });
                        var docs = database.GetCollection("docs");
                        docs.Upsert(new BsonDocument { ["_id"] = 2, ["at"] = operations });
                        for (var read = 0; read < 3; read++) docs.FindById(1);
                    }
                    else PreFixVolumeProbe(files[index]);
                    Interlocked.Increment(ref operations);
                } while (clock.Elapsed < duration);
            }
            catch (Exception error) { failures.Enqueue(error); }
        }) { IsBackground = true }).ToList();
        workers.ForEach(worker => worker.Start());
        workers.ForEach(worker => worker.Join());
        if (!failures.IsEmpty) throw new AggregateException(failures);
        Console.Error.WriteLine($"operations={operations} runtime={Environment.Version}");
        Console.WriteLine("done");
        return true;
    }

    // Diagnostic control only: the body SharedCoordinationPolicy.VolumeFailure had
    // before it stopped enumerating mounts (dev e80e43e6e). It shows whether this runner
    // and runtime reproduce the libc getmntinfo race under the same stress shape.
    private static void PreFixVolumeProbe(string filename)
    {
        var drive = DriveInfo.GetDrives().Where(d => filename.StartsWith(
            d.RootDirectory.FullName.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .OrderByDescending(d => d.RootDirectory.FullName.Length).FirstOrDefault();
        _ = drive != null && drive.DriveType == DriveType.Fixed && drive.DriveFormat.Length > 0;
    }
}
