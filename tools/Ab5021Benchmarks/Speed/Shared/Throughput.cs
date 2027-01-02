using System.Diagnostics;
using AllocationReport;
using LiteDB;

namespace SpeedReport;

/// <summary>Concurrent callers on one Direct database, for a fixed time. One process per combination.</summary>
internal static class Throughput
{
    private const int Documents = 10_000;
    private const int IdsPerCaller = 1_000_000;
    public static readonly string[] Workloads =
    {
        "find_checkpointed", "find_with_log", "find_checkpointed_own_database", "find_with_log_own_database",
        "insert_1_collection", "insert_16_collections", "insert_1_collection_rare_checkpoints", "insert_16_collections_rare_checkpoints"
    };

    /// <param name="open">Opens the numbered database file; the caller disposes it.</param>
    public static object Run(Func<int, LiteDatabase> open, string workload, int callers, bool pool, TimeSpan duration, bool requireSuccess)
    {
        // With a database per caller no lock is shared: the control for what sharing one database costs.
        var databases = Enumerable.Range(0, workload.EndsWith("_own_database", StringComparison.Ordinal) ? callers : 1).Select(open).ToArray();
        try
        {
            return workload switch
            {
                "find_checkpointed" or "find_checkpointed_own_database" => Find(withLog: false),
                "find_with_log" or "find_with_log_own_database" => Find(withLog: true),
                "insert_1_collection" => Insert(databases[0], 1),
                "insert_16_collections" => Insert(databases[0], 16),
                "insert_1_collection_rare_checkpoints" => Insert(databases[0], 1, checkpointPages: 10_000),
                "insert_16_collections_rare_checkpoints" => Insert(databases[0], 16, checkpointPages: 10_000),
                _ => throw new ArgumentException("Unknown workload: " + workload)
            };
        }
        finally
        {
            foreach (var database in databases) database.Dispose();
        }

        object Find(bool withLog)
        {
            var random = new Random(5021);
            var expected = Enumerable.Range(1, Documents).Select(id => Data.Small(id, random)).ToArray();
            var cols = databases.Select(database => Fill(database, expected)).ToArray();
            if (withLog)
            {
                foreach (var entity in expected) entity.Value += 1000;
                foreach (var col in cols) Check.That(col.Update(expected) == Documents, "update into the log");
            }
            // Reads every page into the cache and checks the contents.
            foreach (var col in cols) Check.That(col.FindAll().Zip(expected).All(x => Same(x.First, x.Second)), "stored documents");
            var state = State(databases[0]);
            var run = new CallerRun(callers, (caller, sequence) =>
            {
                // A fixed walk over the ids; callers start at different places.
                var id = (int)((caller * 7919L + sequence * 104_729L) % Documents) + 1;
                if (!Same(cols[caller % cols.Length].FindById(id), expected[id - 1])) throw new WrongResultException();
            });
            run.Execute(pool, duration);
            return Result(run, duration, state, violations: new List<string>(), requireSuccess);
        }

        object Insert(LiteDatabase database, int collections, int checkpointPages = 1000)
        {
            Check.That(database.CheckpointSize == 1000, "default checkpoint size");
            database.CheckpointSize = checkpointPages;
            var cols = Enumerable.Range(0, collections).Select(i => database.GetCollection<SmallEntity>("documents" + i)).ToArray();
            foreach (var col in cols) col.EnsureIndex(x => x.Key, true);
            var warm = database.GetCollection<SmallEntity>("warmup");
            warm.EnsureIndex(x => x.Key, true);
            for (var i = 1; i <= 200; i++) warm.Insert(Entity(i));
            var state = State(database);
            var run = new CallerRun(callers, (caller, sequence) =>
                cols[caller % collections].Insert(Entity(caller * IdsPerCaller + sequence + 1)));
            run.Execute(pool, duration);
            return Result(run, duration, state, Verify(cols, run), requireSuccess);
        }
    }

    private static ILiteCollection<SmallEntity> Fill(LiteDatabase database, SmallEntity[] entities)
    {
        var col = database.GetCollection<SmallEntity>("documents");
        col.EnsureIndex(x => x.Key, true);
        // No automatic checkpoint may empty the log behind the measurement.
        database.CheckpointSize = 0;
        col.Insert(entities);
        database.Checkpoint();
        return col;
    }

    private static SmallEntity Entity(int id) => new() { Id = id, Key = id, Value = id % 1000, Payload = id.ToString("D96") };

    private static bool Same(SmallEntity? a, SmallEntity b) =>
        a != null && a.Id == b.Id && a.Key == b.Key && a.Value == b.Value && a.Payload == b.Payload;

    /// <summary>Every acknowledged insert is stored once and indexed; nothing else is stored.</summary>
    private static List<string> Verify(ILiteCollection<SmallEntity>[] cols, CallerRun run)
    {
        var violations = new List<string>();
        for (var c = 0; c < cols.Length; c++)
        {
            var acknowledged = run.Callers.Where(caller => caller.Index % cols.Length == c)
                .SelectMany(caller => caller.Succeeded.Select(sequence => caller.Index * IdsPerCaller + sequence + 1)).ToHashSet();
            var stored = cols[c].FindAll().ToArray();
            var ids = stored.Select(entity => entity.Id).ToHashSet();
            if (ids.Count != stored.Length) violations.Add($"collection {c}: {stored.Length - ids.Count} documents stored twice");
            var lost = acknowledged.Count(id => !ids.Contains(id));
            if (lost > 0) violations.Add($"collection {c}: {lost} acknowledged inserts are missing");
            var unexpected = ids.Count(id => !acknowledged.Contains(id));
            if (unexpected > 0) violations.Add($"collection {c}: {unexpected} failed inserts are stored");
            if (!stored.All(entity => Same(entity, Entity(entity.Id)))) violations.Add($"collection {c}: wrong contents");
            var byKey = cols[c].Find(Query.All("Key")).Select(entity => entity.Id).ToArray();
            if (!byKey.SequenceEqual(ids.OrderBy(id => id))) violations.Add($"collection {c}: the Key index differs from the documents");
        }
        return violations;
    }

    private static object Result(CallerRun run, TimeSpan duration, object state, List<string> violations, bool requireSuccess)
    {
        var latencies = run.Callers.SelectMany(caller => caller.Latencies).ToArray();
        Array.Sort(latencies);
        double Percentile(double p) => latencies.Length == 0 ? 0 :
            latencies[Math.Min(latencies.Length - 1, (int)Math.Ceiling(p * latencies.Length) - 1)] * 1_000_000.0 / Stopwatch.Frequency;
        var failures = run.Callers.SelectMany(caller => caller.Failures).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Sum(x => x.Value));
        if (failures.Keys.Any(key => key.StartsWith(nameof(WrongResultException), StringComparison.Ordinal))) violations.Add("a find returned a wrong document");
        if (requireSuccess) Check.That(violations.Count == 0 && failures.Count == 0 && latencies.Length > 0,
            string.Join("; ", violations.Concat(failures.Keys)));
        var succeeded = run.Callers.Select(caller => caller.Succeeded.Count).ToArray();
        return new
        {
            succeeded = latencies.Length, failures, violations,
            opsPerSecond = run.Callers.Sum(caller => (long)caller.InTime) / duration.TotalSeconds,
            seconds = run.Seconds, cpuSeconds = run.CpuSeconds, lockContentions = run.LockContentions,
            medianUs = Percentile(0.5), p99Us = Percentile(0.99), maxUs = Percentile(1),
            // Callers that never completed an operation: a median over operations does not show them.
            callersWithoutSuccess = succeeded.Count(count => count == 0),
            maxThreads = run.MaxThreads, maxPoolThreads = run.MaxPoolThreads, state
        };
    }

    /// <summary>What the engine says about its log. Version 0: no page lookup consults the log index.</summary>
    private static object State(LiteDatabase db)
    {
        var info = db.GetCollection("$database").FindAll().Single();
        return new { logFileSize = info["logFileSize"].AsInt64, currentReadVersion = info["currentReadVersion"].AsInt32, timeoutSeconds = db.Timeout.TotalSeconds };
    }

    public static long LogLength(LiteDatabase db) => db.GetCollection("$database").FindAll().Single()["logFileSize"].AsInt64;

    /// <summary>Median and 99th percentile of appending 8 KB and flushing it to the device, in microseconds.</summary>
    public static object DiskFlush(string directory)
    {
        var path = Path.Combine(directory, "flush.tmp");
        var times = new List<double>();
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var page = new byte[8192];
            for (var i = 0; i < 520; i++)
            {
                var started = Stopwatch.GetTimestamp();
                file.Write(page);
                file.Flush(flushToDisk: true);
                if (i >= 20) times.Add(Stopwatch.GetElapsedTime(started).TotalMicroseconds);
            }
        }
        File.Delete(path);
        times.Sort();
        return new { count = times.Count, medianUs = times[times.Count / 2], p99Us = times[(int)(times.Count * 0.99) - 1] };
    }

    private sealed class WrongResultException : Exception
    {
    }
}
