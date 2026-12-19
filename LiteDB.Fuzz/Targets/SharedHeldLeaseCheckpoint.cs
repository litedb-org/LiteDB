using System.Diagnostics;
using System.Reflection;
using LiteDB.Client.Shared;
using LiteDB.Engine;

namespace LiteDB.Fuzz.Targets;

/// <summary>
/// One-file Shared: a checkpoint of this process while another process holds a reader lease.
/// The checkpoint outwaits the lease under its fence (the drain, checkpoint stage "drain-wait")
/// and, when the lease outlives the deadline, keeps the WAL for it. Every other round the holder
/// dies instead of releasing: the next lease scan probes its slot (fault point ProbeHeld) and the
/// checkpoint truncates, since a dead holder's lease protects no reader. Oracle: the held snapshot reads, after
/// the checkpoint, exactly the rows it showed when it was taken, although this process committed
/// a newer version in between.
/// The holder's attach may empty the WAL first: its validation open closes with a checkpoint when
/// the WAL is at the close threshold (<see cref="SharedEngine.CLOSE_CHECKPOINT_PAGES"/>), and no
/// lease exists yet. That happens when a round's workers left a large WAL (a writer that would have
/// emptied it on leaving died, or another was still in use when the last one left). The snapshot
/// then reads the data file only, and the checkpoint next to it has nothing it may copy: every WAL
/// version is newer than the lease. It keeps the WAL; the checkpoint after the lease empties it.
/// </summary>
internal static class SharedHeldLeaseCheckpoint
{
    internal const string ChildName = "shared-hold";
    private const int ExtraRowId = 2; // Workers use ids from 10 000; the control row is 1.
    // More rows than a Shared query buffers (100 values): the holder streams under its lease.
    private const int FillerRows = 120;
    // How long Windows may keep a killed holder's liveness byte locked after the process exited.
    private static readonly TimeSpan DeadLockRelease = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Probe slot liveness on this thread as Windows must, by taking the tested range, and count each
    /// probe that holds a free range (<c>DatabaseFileLock.ProbeHeld</c>): the lease scan tests the
    /// slots that dead workers left. Linux and macOS otherwise probe by query; on Windows only the
    /// count is added. Thread-static, so it covers synchronous calls only, and never an open: its
    /// admission probe has a read-only descriptor, which a Unix write lock refuses (EBADF).
    /// </summary>
    private static T WithLockingProbes<T>(FuzzContext context, Func<T> action)
    {
        var held = 0;
        DatabaseFileLock.EmulateLockingProbe = true;
        DatabaseFileLock.ProbeHeld = _ => held++;
        try { return action(); }
        finally
        {
            DatabaseFileLock.ProbeHeld = null;
            DatabaseFileLock.EmulateLockingProbe = false;
            context.Metrics["heldProbes"] = (context.Metrics.TryGetValue("heldProbes", out var total) ? (int)total : 0) + held;
        }
    }

    internal static async Task RunAsync(FuzzContext context, string database, LiteDatabase db,
        IReadOnlyCollection<BsonDocument> committed, int round, List<string> outcomes)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var argument in new[] { "--child", ChildName, "--database", database }) start.ArgumentList.Add(argument);
        // The snapshot must depend on the WAL (a reader of an empty WAL reads only the data file)
        // and be too large to buffer, so the holder reads it under a lease.
        var rows = db.GetCollection("rows");
        var held = new List<BsonDocument> { new BsonDocument { ["_id"] = ExtraRowId, ["value"] = context.Seed + round } };
        for (var filler = 0; filler < FillerRows; filler++)
            held.Add(new BsonDocument { ["_id"] = ExtraRowId + 1 + filler, ["value"] = filler });
        rows.Upsert(held);
        using var holder = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the lease holder.");
        try
        {
            var holding = await ReadLine(holder);
            context.Check(holding == "holding", "Lease holder did not take its snapshot: " + holding + " " + Error(holder));
            // Nothing writes between the holder's attach and its snapshot: an empty WAL now is the
            // WAL its snapshot was taken over.
            var overData = WalLength(database) == 0;
            // A newer version than the held snapshot, so the checkpoint has WAL to give up or keep.
            var value = held[0]["value"].AsInt32 + 1;
            rows.Upsert(new BsonDocument { ["_id"] = ExtraRowId, ["value"] = value });
            var outcome = Checkpoint(context, db, outcomes);
            context.Trace("held-lease-checkpoint", new { round, outcome });
            context.Check(outcome == (overData ? "nothing:lease" : "partial:lease"),
                "A checkpoint next to a reader lease held past its drain did not keep the WAL for it: " + outcome +
                (overData ? " (the holder's snapshot reads the data file only)" : ""));
            if (overData) context.Metrics["heldLeaseOverData"] = (context.Metrics.TryGetValue("heldLeaseOverData", out var over) ? (int)over : 0) + 1;
            // Every other round the holder dies with its lease published: its slot keeps the lease
            // and the ready mark, but nothing holds its liveness byte any more.
            var dies = round % 2 == 0;
            if (dies)
            {
                holder.Kill(entireProcessTree: true);
                await WaitForExit(holder);
            }
            else
            {
                await holder.StandardInput.WriteLineAsync("release");
                await holder.StandardInput.FlushAsync();
                var released = await ReadLine(holder);
                context.Check(released == "released:" + Digest(committed.Concat(held)),
                    "A snapshot held in another process changed across a checkpoint next to it: " + released + " " + Error(holder));
                await WaitForExit(holder);
                context.Check(holder.ExitCode == 0, $"Lease holder exited {holder.ExitCode}: {Error(holder)}");
            }
            // Alone again (the workers and the holder have exited): the WAL goes with the lease. A dead
            // holder's lease is no reader: the scan's liveness probe takes its byte and finds it free.
            // Also the progress a lease over the data file only delayed ("nothing:lease" above).
            outcome = Checkpoint(context, db, outcomes);
            // Windows unlocks a terminated process's byte ranges some time after the process has
            // exited ("the time it takes for the operating system to unlock these locks depends
            // upon available system resources", LockFileEx). Until then the probe finds the dead
            // holder's liveness byte held and its lease keeps the WAL, the safe reading; a drain
            // outwaits it for milliseconds only. The WAL must still go once the byte is free.
            if (dies && OperatingSystem.IsWindows() && outcome.EndsWith(":lease", StringComparison.Ordinal))
            {
                var waited = Stopwatch.StartNew();
                while (outcome.EndsWith(":lease", StringComparison.Ordinal) && waited.Elapsed < DeadLockRelease)
                {
                    await Task.Delay(100);
                    outcome = Checkpoint(context, db, outcomes);
                }
                context.Metrics["heldLeaseDelayedRelease"] = (context.Metrics.TryGetValue("heldLeaseDelayedRelease", out var delayed) ? (int)delayed : 0) + 1;
                context.Metrics["heldLeaseDelayedReleaseMs"] = Math.Max(context.Metrics.TryGetValue("heldLeaseDelayedReleaseMs", out var longest) ? (int)longest : 0, (int)waited.ElapsedMilliseconds);
            }
            context.Check(outcome == "truncated",
                $"The checkpoint after the lease {(dies ? "holder died" : "ended")} kept the WAL: {outcome}");
            var row = rows.FindById(ExtraRowId);
            context.Check(row != null && row["value"].AsInt32 == value, "The commit made next to a held lease was lost.");
            var metric = dies ? "heldLeaseDeaths" : "heldLeaseReleases";
            context.Metrics[metric] = (context.Metrics.TryGetValue(metric, out var total) ? (int)total : 0) + 1;
        }
        finally
        {
            if (!holder.HasExited) holder.Kill(entireProcessTree: true);
        }
    }

    /// <summary>A checkpoint of <paramref name="db"/> and what its last attempt did.</summary>
    private static string Checkpoint(FuzzContext context, LiteDatabase db, List<string> outcomes)
    {
        lock (outcomes) outcomes.Clear();
        WithLockingProbes(context, () => { db.Checkpoint(); return 0; });
        lock (outcomes) return outcomes.Count == 0 ? "none" : outcomes[outcomes.Count - 1];
    }

    /// <summary>Child: hold a reader (lease) open until told to release it, then report every row it read.</summary>
    internal static int RunChild(FuzzOptions options)
    {
        var settings = new EngineSettings { Filename = options.Database, DurableCommits = true, TransactionPageLimit = 4 };
        using var engine = new SharedEngine(settings);
        using var db = new LiteDatabase(engine, disposeOnClose: false);
        var rows = new List<BsonDocument>();
        using (var reader = engine.Query("rows", new Query()))
        {
            if (reader.Read()) rows.Add(reader.Current.AsDocument);
            Console.WriteLine("holding");
            Console.Out.Flush();
            if (Console.ReadLine() != "release") return 3;
            while (reader.Read()) rows.Add(reader.Current.AsDocument);
        }
        Console.WriteLine("released:" + Digest(rows));
        Console.Out.Flush();
        return 0;
    }

    /// <summary>Physical length of the database's WAL file; 0 when it is empty or absent (no encryption here).</summary>
    private static long WalLength(string database)
    {
        var log = Path.ChangeExtension(database, null) + "-log.db";
        return File.Exists(log) ? new FileInfo(log).Length : 0;
    }

    private static string Digest(IEnumerable<BsonDocument> rows) => string.Join(",",
        rows.OrderBy(row => row["_id"].AsInt32).Select(row => row["_id"].AsInt32 + "=" + row["value"]));

    private static async Task<string> ReadLine(Process process)
    {
        var line = process.StandardOutput.ReadLineAsync();
        if (await Task.WhenAny(line, Task.Delay(TimeSpan.FromSeconds(60))) != line)
            throw new FuzzFailureException("Lease holder did not answer within 60 seconds.");
        return await line;
    }

    private static string Error(Process process) => process.HasExited ? process.StandardError.ReadToEnd() : "";

    private static async Task WaitForExit(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new FuzzFailureException($"Lease holder {process.Id} hung for 90 seconds.");
        }
    }
}
