using System.Text.Json;

namespace LiteDB.Fuzz;

/// <summary>One declared generation-contract change: the targets whose traces it changes for the same input.</summary>
internal sealed record FuzzGenerationContract(int Version, string Id, string[] Targets, string Reason, string Decision);

internal sealed record FuzzGenerationContractFile(int SchemaVersion, FuzzGenerationContract[] Contracts);

/// <summary>
/// Re-pins retained interesting cases whose trace a declared generation-contract change altered
/// (<c>Corpus/generation-contracts.json</c>, decision in docs/fuzz-generation-contracts.md).
/// </summary>
/// <remarks>
/// A retained case pins the trace its recording build produced. A change that alters what a target traces
/// for the same recorded input (an engine I/O event count, say) makes every case recorded before it drift
/// although no oracle failed. Such a case, recorded under an older contract for a target the change lists,
/// replays once without its trace pin: its input pin and every oracle still apply, and only a passing replay
/// is re-pinned, to the trace it produced. The old hash stays in <see cref="FuzzCorpusCase.PreviousTraceHashes"/>
/// and every re-pin is listed in <see cref="RepinnedFile"/>. Permanent <c>regressions.json</c> pins are never
/// re-pinned here; they follow the documented manual re-pin.
/// </remarks>
internal static class FuzzCorpusRepin
{
    internal const string RepinnedFile = "interesting-corpus-repinned.jsonl";

    private static readonly Lazy<FuzzGenerationContract[]> Registry = new(() =>
        LoadContracts(Path.Combine(AppContext.BaseDirectory, "Corpus", "generation-contracts.json")));

    /// <summary>The contract new recordings are made under: the newest declared change, 0 before any.</summary>
    internal static int Current => Registry.Value.Length == 0 ? 0 : Registry.Value.Max(item => item.Version);

    internal static FuzzGenerationContract[] LoadContracts(string path)
    {
        var file = System.Text.Json.JsonSerializer.Deserialize<FuzzGenerationContractFile>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (file?.SchemaVersion != 1 || file.Contracts == null)
            throw new InvalidDataException("Unsupported or empty fuzz generation-contract registry.");
        foreach (var item in file.Contracts)
        {
            if (item.Version <= 0 || string.IsNullOrWhiteSpace(item.Id) || item.Targets is not { Length: > 0 } ||
                string.IsNullOrWhiteSpace(item.Reason) || string.IsNullOrWhiteSpace(item.Decision))
                throw new InvalidDataException("Every generation contract needs a positive version, an id, targets, " +
                    "a reason and a decision.");
        }
        if (file.Contracts.Select(item => item.Version).Distinct().Count() != file.Contracts.Length)
            throw new InvalidDataException("Generation contract versions must be unique.");
        return file.Contracts;
    }

    /// <summary>The newest change that altered this retained case's traces since it was recorded, or null.</summary>
    internal static FuzzGenerationContract StaleContract(FuzzCorpusCase item) =>
        StaleContract(item, Registry.Value);

    internal static FuzzGenerationContract StaleContract(FuzzCorpusCase item, IEnumerable<FuzzGenerationContract> contracts) =>
        item.TraceHash == null ? null : contracts
            .Where(change => change.Version > item.GenerationContract && change.Targets.Contains(item.Target))
            .OrderByDescending(change => change.Version).FirstOrDefault();

    /// <summary>
    /// After the campaign: re-pin each stale retained case whose unpinned replay passed, in
    /// <c>interesting-corpus.jsonl</c>, before the final corpus merge reads it.
    /// </summary>
    internal static void Apply(string root, IEnumerable<(FuzzCorpusCase Case, FuzzGenerationContract Change,
        IReadOnlyList<RunResult> Results)> replays)
    {
        var repins = new List<(FuzzCorpusCase Case, FuzzGenerationContract Change, string TraceHash)>();
        foreach (var (item, change, results) in replays)
        {
            if (change == null || results is not [{ Passed: true } result]) continue;
            var traceHash = ReplayedTraceHash(result.Directory);
            if (traceHash != null) repins.Add((item, change, traceHash));
        }
        var path = Path.Combine(root, "interesting-corpus.jsonl");
        if (repins.Count == 0 || !File.Exists(path)) return;

        var applied = new List<object>();
        var lines = File.ReadAllLines(path).Select(line =>
        {
            var stored = FuzzCorpus.ParseInteresting(line);
            var match = stored == null ? default : repins.FirstOrDefault(repin => SameCase(repin.Case, stored));
            if (match.Case == null) return line;
            var current = Current;
            var repinned = stored with
            {
                TraceHash = match.TraceHash, GenerationContract = Math.Max(current, match.Change.Version),
                PreviousTraceHashes = (stored.PreviousTraceHashes ?? Array.Empty<string>())
                    .Append(stored.TraceHash).ToArray()
            };
            applied.Add(new
            {
                stored.Target, stored.Seed, stored.Count, stored.Signature, stored.InputHash,
                previousTraceHash = stored.TraceHash, traceHash = match.TraceHash, contract = match.Change.Id,
                version = match.Change.Version, reason = match.Change.Reason, decision = match.Change.Decision
            });
            return System.Text.Json.JsonSerializer.Serialize(repinned);
        }).ToArray();
        if (applied.Count == 0) return;
        File.WriteAllLines(path, lines);
        File.AppendAllLines(Path.Combine(root, RepinnedFile),
            applied.Select(item => System.Text.Json.JsonSerializer.Serialize(item)));
        Console.WriteLine($"CORPUS: re-pinned {applied.Count} retained interesting case(s) to the trace their " +
            $"passing replay produced after generation-contract change(s) " +
            $"{string.Join(", ", repins.Select(repin => repin.Change.Id).Distinct())}; see {RepinnedFile}.");
    }

    private static bool SameCase(FuzzCorpusCase replayed, FuzzCorpusCase stored) =>
        replayed.Target == stored.Target && replayed.Seed == stored.Seed && replayed.Count == stored.Count &&
        replayed.Signature == stored.Signature && replayed.InputFile == stored.InputFile &&
        replayed.InputHash == stored.InputHash && replayed.TraceHash == stored.TraceHash &&
        replayed.GenerationContract == stored.GenerationContract;

    private static string ReplayedTraceHash(string directory)
    {
        var path = Path.Combine(directory, "run.json");
        if (!File.Exists(path)) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var run = document.RootElement;
        return run.TryGetProperty("status", out var status) && status.GetString() == "passed" &&
            run.TryGetProperty("traceHash", out var hash) && hash.ValueKind == JsonValueKind.String
            ? hash.GetString() : null;
    }
}
