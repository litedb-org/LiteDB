using System.Text.Json;

namespace LiteDB.Fuzz;

/// <summary>What the artifact budget (#3032) keeps, drops and notes when it stops a run.</summary>
internal static partial class FuzzArtifacts
{
    /// <summary>Remove a minimization trial's files, keeping only the record that it timed out.</summary>
    internal static void PruneTrial(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != "trial-timeout.json").ToArray())
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The failure ID a run's child already recorded (its <c>run.json</c>, or its <c>replay.json</c> when
    /// <c>run.json</c> is being rewritten), or a placeholder when the child had begun recording one
    /// (<c>failure-before-minimization.txt</c>) but not finished; null for no failure.
    /// </summary>
    internal static string RecordedFailureId(string directory)
    {
        foreach (var (file, property) in new[] { ("run.json", "failureId"), ("replay.json", "FailureId") })
        {
            using var document = ReadJson(Path.Combine(directory, file));
            if (document != null && document.RootElement.TryGetProperty(property, out var id) &&
                id.ValueKind == JsonValueKind.String)
                return id.GetString();
        }
        return ReadFailureIdentity(directory) ??
            (File.Exists(Path.Combine(directory, "failure-before-minimization.txt")) ? "" : null);
    }

    /// <summary>
    /// Written after a campaign's final corpus merge when no run of it was budget-stopped: the retained
    /// corpus is complete and may be carried to the next campaign (the nightly saves its cache on it).
    /// </summary>
    internal const string CorpusCompleteFile = "corpus-complete.json";

    internal static void ClearCorpusComplete(string root)
    {
        var path = Path.Combine(root, CorpusCompleteFile);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <returns>True when the marker was written.</returns>
    internal static bool MarkCorpusComplete(string root, IReadOnlyCollection<RunResult> results)
    {
        var budgetStops = results.Count(result => result.BudgetStopped);
        if (budgetStops != 0)
        {
            Console.WriteLine($"CORPUS: not marked complete; {budgetStops} run(s) were budget-stopped.");
            return false;
        }
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, CorpusCompleteFile), System.Text.Json.JsonSerializer.Serialize(new
        {
            schemaVersion = 1, mergedUtc = DateTimeOffset.UtcNow, runs = results.Count,
            failedRuns = results.Count(result => !result.Passed)
        }, JsonOptions));
        return true;
    }

    /// <summary>The failure ID the child wrote before anything else about its failure (<see cref="FailureIdFile"/>).</summary>
    internal const string FailureIdFile = "failure.id";

    internal static Task WriteFailureIdentityAsync(string directory, string failureId) =>
        File.WriteAllTextAsync(Path.Combine(directory, FailureIdFile), failureId);

    private static string ReadFailureIdentity(string directory)
    {
        var path = Path.Combine(directory, FailureIdFile);
        if (!File.Exists(path)) return null;
        var id = File.ReadAllText(path).Trim();
        return id.Length == 0 ? null : id;
    }

    /// <summary>
    /// A budget stop reached a run that had already recorded a failure. The failure keeps its identity and
    /// replayable input; only the interrupted minimization's trials are dropped, and the stop is noted.
    /// </summary>
    internal static async Task KeepFailureAfterBudgetStopAsync(string directory, string target, int seed, int count,
        DateTimeOffset started, string verdict, long accounted, long budget, string output, string error, string input,
        bool durationBound = false)
    {
        long removedBytes = 0;
        var trials = Path.Combine(directory, "minimization");
        if (Directory.Exists(trials))
        {
            removedBytes = DirectorySize(trials);
            try { Directory.Delete(trials, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "budget-stop.json"), System.Text.Json.JsonSerializer.Serialize(new
        {
            verdict, accounted, budget, removedMinimizationBytes = removedBytes,
            note = "The artifact budget stopped this run after it recorded its failure; minimization was interrupted. " +
                "The failure, its replay.json and input.bin are kept unchanged."
        }, JsonOptions));
        // The child may have been killed while writing its result. Without a complete run.json, record what
        // the parent knows (keeping the evidence). With one, rebuild a missing or truncated replay.json from
        // it, so the failure stays classifiable and replayable under its own ID.
        using var run = ReadJson(Path.Combine(directory, "run.json"));
        if (run == null)
        {
            // Killed while rewriting run.json after minimization: the replay written with the original
            // result is still complete. Keep it and rebuild run.json from it instead of replacing both.
            var kept = ReadReplayOrNull(Path.Combine(directory, "replay.json"));
            if (kept?.FailureId != null)
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "run.json"), System.Text.Json.JsonSerializer.Serialize(new
                {
                    schemaVersion = 1, status = "failed", target = kept.Target, seed = kept.Seed, count = kept.Count,
                    steps = kept.Count, durationBound = kept.DurationBound,
                    requestedDurationSeconds = kept.OriginalDurationSeconds, failureId = kept.FailureId,
                    inputHash = kept.InputHash, traceHash = kept.TraceHash, startedUtc = started,
                    finishedUtc = DateTimeOffset.UtcNow,
                    note = "Rebuilt from replay.json: the budget stopped the child while it rewrote run.json."
                }, JsonOptions));
                return;
            }
            // Stopped before the first result: the failure ID written first keeps its identity, and the replay
            // runs the steps the child started, so it reaches the failing step.
            await WriteAbnormalTerminationAsync(directory, target, seed, count, started, -1, false, output, error, input,
                ReadFailureIdentity(directory), durationBound);
            return;
        }
        var failureId = run.RootElement.GetProperty("failureId").GetString();
        var replayPath = Path.Combine(directory, "replay.json");
        using (var existing = ReadJson(replayPath))
        {
            if (existing != null && existing.RootElement.TryGetProperty("FailureId", out var id) && id.GetString() == failureId)
                return;
        }
        var root = run.RootElement;
        var recordedDuration = root.TryGetProperty("durationBound", out var bound) && bound.ValueKind == JsonValueKind.True;
        var recordedCount = root.GetProperty("count").GetInt32();
        var steps = root.TryGetProperty("steps", out var executed) ? executed.GetInt32() : recordedCount;
        double? requested = root.TryGetProperty("requestedDurationSeconds", out var seconds) &&
            seconds.ValueKind == JsonValueKind.Number ? seconds.GetDouble() : null;
        var replay = new FuzzReplay(root.GetProperty("target").GetString(), root.GetProperty("seed").GetInt32(),
            recordedDuration ? Math.Max(1, steps) : recordedCount, recordedDuration, requested, failureId,
            File.Exists(Path.Combine(directory, "input.bin")) ? "input.bin" : null,
            OptionalString(root, "inputHash"), OptionalString(root, "traceHash"));
        await File.WriteAllTextAsync(replayPath, System.Text.Json.JsonSerializer.Serialize(replay, JsonOptions));
    }

    private static FuzzReplay ReadReplayOrNull(string path)
    {
        if (!File.Exists(path)) return null;
        try { return ReadReplay(path); }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
        catch (InvalidDataException) { return null; }
    }

    private static JsonDocument ReadJson(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonDocument.Parse(File.ReadAllText(path)); }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    private static string OptionalString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <param name="durationBound">
    /// A stopped duration epoch: its replay runs the steps it executed in duration mode, not the campaign's
    /// <paramref name="count"/>, so the replay reaches every recorded operation.
    /// </param>
    internal static async Task WriteArtifactBudgetFailureAsync(string directory, string target, int seed, int count,
        DateTimeOffset started, long size, long accounted, long budget, long runShare, string output, string error,
        string input, bool durationBound = false)
    {
        long removedBytes = 0;
        // The replay input, offsets, metadata and markers stay; databases, coverage, dumps and the logs a
        // replay regenerates go, so a log-heavy target does not keep its overflow after the stop.
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path) is "coverage.xml" or "hang.dmp" or "trace.jsonl" or "interesting.jsonl" or
                    FuzzOracleState.OutcomesFile or FuzzOracleState.ConnectionCleanFile or
                    FuzzOracleState.QuiescentFile or FuzzOracleState.FaultsFile))
        {
            try { removedBytes += new FileInfo(path).Length; File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var note = $"ARTIFACT BUDGET: the artifact root's accounted bytes reached {accounted} (budget {budget}) because " +
            $"this run directory held {size} bytes, more than its {runShare}-byte scratch allowance; removed {removedBytes} bytes of databases, coverage and regenerable logs. " +
            "input.bin replays the run.";
        await WriteAbnormalTerminationAsync(directory, target, seed, count, started, -1, false,
            output + Environment.NewLine + note + Environment.NewLine, error, input,
            $"ARTIFACT_BUDGET_{Safe(target).ToUpperInvariant()}", durationBound);
    }

    /// <summary>
    /// Steps a killed child started: its mapped step counter, which a kill cannot leave behind; the offset
    /// entries and the last heartbeat (both written lazily) only for directories without one.
    /// </summary>
    internal static int ExecutedSteps(string directory)
    {
        var steps = 0L;
        var counter = Path.Combine(directory, StepsFile);
        if (File.Exists(counter))
        {
            using var stream = new FileStream(counter, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> value = stackalloc byte[sizeof(long)];
            if (stream.Length >= sizeof(long))
            {
                stream.ReadExactly(value);
                steps = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(value);
            }
        }
        var offsets = Path.Combine(directory, InputOffsetsFile);
        if (File.Exists(offsets)) steps = Math.Max(steps, new FileInfo(offsets).Length / sizeof(long));
        var heartbeat = Path.Combine(directory, "heartbeat.txt");
        if (File.Exists(heartbeat))
        {
            var text = File.ReadAllText(heartbeat);
            var marker = text.LastIndexOf("step=", StringComparison.Ordinal);
            if (marker >= 0 && long.TryParse(text[(marker + 5)..].Trim(), out var beat)) steps = Math.Max(steps, beat);
        }
        return (int)Math.Min(steps, int.MaxValue);
    }
}
