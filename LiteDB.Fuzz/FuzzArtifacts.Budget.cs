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
    /// The failure ID a run's child already recorded (its <c>run.json</c>), or a placeholder when the child
    /// had begun recording one (<c>failure-before-minimization.txt</c>) but not finished; null for no failure.
    /// </summary>
    internal static string RecordedFailureId(string directory)
    {
        var run = Path.Combine(directory, "run.json");
        if (File.Exists(run))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(run));
                if (document.RootElement.TryGetProperty("failureId", out var id) && id.ValueKind == JsonValueKind.String)
                    return id.GetString();
            }
            catch (JsonException) { }
            catch (IOException) { }
        }
        return File.Exists(Path.Combine(directory, "failure-before-minimization.txt")) ? "" : null;
    }

    /// <summary>
    /// A budget stop reached a run that had already recorded a failure. The failure keeps its identity and
    /// replayable input; only the interrupted minimization's trials are dropped, and the stop is noted.
    /// </summary>
    internal static async Task KeepFailureAfterBudgetStopAsync(string directory, string target, int seed, int count,
        DateTimeOffset started, string verdict, long accounted, long budget, string output, string error, string input)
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
        // The child had not finished writing run.json: record what the parent knows, keeping the evidence.
        if (!File.Exists(Path.Combine(directory, "run.json")))
            await WriteAbnormalTerminationAsync(directory, target, seed, count, started, -1, false, output, error, input);
    }

    internal static async Task WriteArtifactBudgetFailureAsync(string directory, string target, int seed, int count,
        DateTimeOffset started, long size, long accounted, long budget, long runShare, string output, string error,
        string input)
    {
        long removedBytes = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path) is "coverage.xml" or "hang.dmp"))
        {
            try { removedBytes += new FileInfo(path).Length; File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var note = $"ARTIFACT BUDGET: the artifact root's accounted bytes reached {accounted} (budget {budget}) because " +
            $"this run directory held {size} bytes, more than its {runShare}-byte scratch allowance; removed {removedBytes} bytes of databases/coverage. " +
            "input.bin replays the run.";
        await WriteAbnormalTerminationAsync(directory, target, seed, count, started, -1, false,
            output + Environment.NewLine + note + Environment.NewLine, error, input,
            $"ARTIFACT_BUDGET_{Safe(target).ToUpperInvariant()}");
    }
}
