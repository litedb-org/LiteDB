using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace LiteDB.Fuzz;

internal sealed record FuzzReplay(string Target, int Seed, int Count, bool DurationBound = false,
    double? OriginalDurationSeconds = null, string FailureId = null, string InputFile = null,
    string InputHash = null, string TraceHash = null);

internal static partial class FuzzArtifacts
{
    /// <summary>Step start offsets in the decoded input stream: entry <c>i</c> (a u64) is where step <c>i + 1</c> starts.</summary>
    internal const string InputOffsetsFile = "input-offsets.bin";
    /// <summary>The JSON-lines offsets of recordings made before #3032, still read for their artifacts.</summary>
    internal const string LegacyInputOffsetsFile = "input-offsets.jsonl";
    /// <summary>The started-step count (a little-endian u64, memory-mapped by the child so a kill cannot lose it).</summary>
    internal const string StepsFile = "steps.bin";
    // Stands in for a candidate's trace prefix hash until the candidate is kept.
    private static readonly string PendingTraceHash = new('?', 1);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
#if NET10_0_OR_GREATER
    private const string TargetFramework = "net10.0";
#else
    private const string TargetFramework = "net8.0";
#endif

    internal static string CreateRunDirectory(string root, string target, int seed, int worker)
    {
        var run = Guid.NewGuid().ToString("N")[..8];
        var name = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Safe(target)}-s{seed}-w{worker}-r{run}";
        return Path.GetFullPath(Path.Combine(root, name));
    }

    internal static async Task WriteResultAsync(FuzzContext context, DateTimeOffset started, Exception error)
    {
        var finished = DateTimeOffset.UtcNow;
        // Words a retained prefix lacked for draws after the step loop (#3172; FuzzInputRandom.EndSteps),
        // on every result path: a final validation that fails after drawing them must show it too.
        if (context.Input.TailWords != 0) context.Metrics["inputTailWords"] = context.Input.TailWords;
        var sha = Git("rev-parse", "HEAD") ?? "unknown";
        var workingTreeDirty = !string.IsNullOrEmpty(Git("status", "--porcelain"));
        var result = new
        {
            schemaVersion = 1, status = error == null ? "passed" : "failed", target = context.Target,
            seed = context.Seed, count = context.Count, steps = context.Steps, startedUtc = started,
            finishedUtc = finished, durationSeconds = (finished - started).TotalSeconds, gitSha = sha, workingTreeDirty,
            os = RuntimeInformation.OSDescription, runtime = RuntimeInformation.FrameworkDescription,
            architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            culture = CultureInfo.CurrentCulture.Name, timezone = TimeZoneInfo.Local.Id,
            globalizationInvariant = string.Equals(Environment.GetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"), "1", StringComparison.Ordinal),
            durationBound = context.DurationBound, requestedDurationSeconds = context.RequestedDuration?.TotalSeconds,
            inputHash = context.Input.Hash(), traceHash = context.TraceHash(),
            failureId = error == null ? null : FailureIdentity.Get(error), minimizedCount = context.MinimizedCount,
            metrics = context.Metrics, error = error?.ToString()
        };
        await File.WriteAllTextAsync(Path.Combine(context.DirectoryPath, "run.json"),
            System.Text.Json.JsonSerializer.Serialize(result, JsonOptions));
        await File.WriteAllTextAsync(Path.Combine(context.DirectoryPath, "replay.json"),
            System.Text.Json.JsonSerializer.Serialize(Replay(context, error), JsonOptions));
        if (context.MinimizedCount.HasValue)
            await File.WriteAllTextAsync(Path.Combine(context.DirectoryPath, "minimized-replay.json"),
                System.Text.Json.JsonSerializer.Serialize(new FuzzReplay(context.Target, context.Seed,
                    context.MinimizedCount.Value, context.DurationBound, context.RequestedDuration?.TotalSeconds,
                    error == null ? null : FailureIdentity.Get(error), "input.bin", context.Input.Hash(), context.TraceHash()), JsonOptions));
        // A failure keeps a copy of every registered database; a pass needs none (seed replay recreates them).
        if (error != null) CopyRegisteredFiles(context);

        var summary = new StringBuilder()
            .AppendLine($"# LiteDB fuzz result: {context.Target}").AppendLine()
            .AppendLine($"- Status: **{(error == null ? "PASS" : "FAIL")}**")
            .AppendLine($"- Seed: `{context.Seed}`")
            .AppendLine($"- Steps: `{context.Steps}` / requested `{context.Count}`")
            .AppendLine($"- Duration: `{(finished - started).TotalSeconds:F3}s`")
            .AppendLine($"- Git SHA: `{sha}`")
            .AppendLine($"- Working tree dirty: `{workingTreeDirty}`")
            .AppendLine($"- Environment: `{RuntimeInformation.OSDescription}`, `{RuntimeInformation.FrameworkDescription}`, `{RuntimeInformation.ProcessArchitecture}`")
            .AppendLine($"- Culture/timezone: `{CultureInfo.CurrentCulture.Name}` / `{TimeZoneInfo.Local.Id}`")
            .AppendLine($"- Failure ID: `{(error == null ? "n/a" : FailureIdentity.Get(error))}`")
            .AppendLine($"- Input SHA-256: `{context.Input.Hash()}`")
            .AppendLine($"- Trace SHA-256: `{context.TraceHash()}`")
            .AppendLine($"- Replay: `dotnet run --project LiteDB.Fuzz -c Release -f {TargetFramework} -- --replay {Path.Combine(context.DirectoryPath, "replay.json")}`");
        if (context.Metrics.Count != 0)
        {
            summary.AppendLine().AppendLine("## Metrics").AppendLine();
            foreach (var metric in context.Metrics) summary.AppendLine($"- {metric.Key}: `{metric.Value}`");
        }
        if (error != null) summary.AppendLine().AppendLine("## Failure").AppendLine().AppendLine("```").AppendLine(error.ToString()).AppendLine("```");
        if (context.MinimizedCount.HasValue)
            summary.AppendLine().AppendLine($"- Automatically minimized failing prefix: `{context.MinimizedCount}` steps (`minimized-replay.json`).");
        await File.WriteAllTextAsync(Path.Combine(context.DirectoryPath, "summary.md"), summary.ToString());
    }

    internal static FuzzReplay ReadReplay(string path) =>
        System.Text.Json.JsonSerializer.Deserialize<FuzzReplay>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidDataException("Replay file was empty.");

    internal static void PruneSuccessfulDurationRun(string directory)
    {
        var replayPath = Path.Combine(directory, "replay.json");
        var replay = ReadReplay(replayPath);
        if (!replay.DurationBound || replay.FailureId != null) return;

        var removedFiles = 0;
        long removedBytes = 0;
        // coverage.xml has been folded into coverage-signatures.txt/coverage-novelty.json by now, and
        // the trace's hash is recorded in run.json/replay.json; the seed replay regenerates both. The
        // oracle evidence files of a passed run record only checks that passed (#3032: they grew the
        // root by ~10 MB per concurrent epoch); markers.json keeps its reachability evidence. Its
        // interesting.jsonl has been merged into interesting-corpus.jsonl (compact-codec writes ~60 MB
        // of it in 30 seconds).
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) is "input.bin" or InputOffsetsFile or LegacyInputOffsetsFile or "coverage.xml" or "trace.jsonl" or "interesting.jsonl" or
                FuzzOracleState.OutcomesFile or FuzzOracleState.ConnectionCleanFile or FuzzOracleState.QuiescentFile or FuzzOracleState.FaultsFile ||
                path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)))
        {
            removedBytes += new FileInfo(path).Length;
            File.Delete(path);
            removedFiles++;
        }

        var seedReplay = replay with { InputFile = null };
        File.WriteAllText(replayPath, System.Text.Json.JsonSerializer.Serialize(seedReplay, JsonOptions));
        File.WriteAllText(Path.Combine(directory, "retention.json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                policy = "successful-duration-run",
                removedFiles,
                removedBytes,
                retained = new[] { "run metadata and hashes", "seed replay", "trace hash", "merged novelty corpus", "coverage novelty", "reachability markers" },
                failureArtifactsAlwaysRetained = true
            }, JsonOptions));
    }

    internal static async Task WriteAbnormalTerminationAsync(string directory, string target, int seed,
        int count, DateTimeOffset started, int exitCode, bool hung, string output, string error, string input,
        string failureIdOverride = null, bool durationBound = false, TimeSpan? hashLimit = null)
    {
        Directory.CreateDirectory(directory);
        // A duration epoch ignores the campaign count: its replay runs the steps the child started, in
        // duration mode, so it reaches the step that hung, crashed or was stopped.
        if (durationBound) count = Math.Max(1, ExecutedSteps(directory));
        var failureId = failureIdOverride ?? (hung ? $"HANG_{Safe(target).ToUpperInvariant()}" :
            $"CHILD_EXIT_{Safe(target).ToUpperInvariant()}_{exitCode}");
        var replayInput = "input.bin";
        var localInput = Path.Combine(directory, replayInput);
        if (input != null && File.Exists(input) && !File.Exists(localInput)) File.Copy(input, localInput, true);
        string inputHash = null;
        if (File.Exists(localInput))
        {
            // An input the child rejected (an unsupported record, say) must not stop the parent from
            // recording the termination: keep the input as it is and say why it has no hash.
            // A compact input can declare far more words than were ever drawn; nothing else bounds this hash.
            var limit = hashLimit ?? TimeSpan.FromMinutes(2);
            var clock = Stopwatch.StartNew();
            try
            {
                inputHash = FuzzInputFormat.Hash(localInput, () =>
                {
                    if (clock.Elapsed > limit) throw new TimeoutException();
                });
            }
            catch (InvalidDataException invalid)
            {
                error += $"{Environment.NewLine}input.bin could not be decoded: {invalid.Message}{Environment.NewLine}";
            }
            catch (TimeoutException)
            {
                error += $"{Environment.NewLine}input.bin was not hashed: decoding it took longer than " +
                    $"{limit.TotalSeconds:F0} s.{Environment.NewLine}";
            }
        }
        var tracePath = Path.Combine(directory, "trace.jsonl");
        var traceHash = File.Exists(tracePath) ? Hash(tracePath) : null;
        var result = new
        {
            schemaVersion = 1, status = hung ? "hung" : "crashed", target, seed, count,
            startedUtc = started, finishedUtc = DateTimeOffset.UtcNow, exitCode, failureId,
            standardOutput = output, standardError = error, inputHash, traceHash
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "run.json"),
            System.Text.Json.JsonSerializer.Serialize(result, JsonOptions));
        await File.WriteAllTextAsync(Path.Combine(directory, "replay.json"),
            System.Text.Json.JsonSerializer.Serialize(new FuzzReplay(target, seed, count, durationBound, null,
                failureId, File.Exists(localInput) ? replayInput : null, inputHash, traceHash), JsonOptions));
        await File.WriteAllTextAsync(Path.Combine(directory, "stdout.txt"), output);
        await File.WriteAllTextAsync(Path.Combine(directory, "stderr.txt"), error);
        await File.WriteAllTextAsync(Path.Combine(directory, "summary.md"),
            $"# LiteDB fuzz result: {target}\n\n- Status: **{(hung ? "HANG" : "CRASH")}**\n" +
            $"- Seed: `{seed}`\n- Exit code: `{exitCode}`\n- Failure ID: `{failureId}`\n");
    }

    internal static void MergeInterestingCorpus(IEnumerable<RunResult> results, string root)
    {
        var entries = new Dictionary<string, InterestingCandidate>(StringComparer.Ordinal);
        var retained = Path.Combine(root, "interesting-corpus.jsonl");
        if (File.Exists(retained))
        {
            foreach (var line in File.ReadLines(retained))
            {
                var item = FuzzCorpus.ParseInteresting(line);
                // A case without its input file cannot replay (FuzzCorpus.LoadInteresting reports it); do not list it again.
                if (item != null && FuzzCorpus.HasInput(root, item)) Add(new InterestingCandidate(item, null, null));
            }
        }
        foreach (var result in results.OrderBy(item => item.Target).ThenBy(item => item.Seed))
        {
            var path = Path.Combine(result.Directory, "interesting.jsonl");
            if (!File.Exists(path)) continue;
            var replayPath = Path.Combine(result.Directory, "replay.json");
            if (!File.Exists(replayPath)) continue;
            var replay = ReadReplay(replayPath);
            var input = Path.Combine(result.Directory, "input.bin");
            var hasInput = File.Exists(input);
            var hasTrace = File.Exists(Path.Combine(result.Directory, "trace.jsonl"));
            foreach (var line in File.ReadLines(path))
            {
                var novelty = FuzzCorpus.ParseInteresting(line);
                if (novelty?.Signature == null) continue;
                var relativeInput = Path.Combine("interesting-inputs",
                    $"{Safe(novelty.Target)}-s{novelty.Seed}-{Safe(novelty.Signature)}.bin");
                var count = Math.Max(1, novelty.Count);
                var item = novelty with
                {
                    Count = count,
                    Reason = $"Retained semantic-coverage signature {novelty.Signature} from a previous campaign.",
                    GenerationContract = FuzzCorpusRepin.Current, PreviousTraceHashes = null,
                    DurationBound = replay.DurationBound,
                    OriginalDurationSeconds = replay.OriginalDurationSeconds,
                    InputFile = hasInput ? relativeInput.Replace('\\', '/') : null,
                    InputHash = null,
                    // Selection only asks whether a trace hash exists; the hash itself, which reads the whole
                    // trace, is computed below for the few kept cases. Doing it per novelty line was quadratic
                    // (#3032: compact-codec records a signature every step and stalled the runner for hours).
                    TraceHash = hasTrace ? PendingTraceHash : null
                };
                Add(new InterestingCandidate(item, hasInput ? input : null, result.Directory));
            }
        }
        Directory.CreateDirectory(root);
        // Keep exactly what the next campaign replays (FuzzCorpus.LoadInteresting): the strongest
        // case per target/seed, and at most MaximumRetainedCasesPerTarget per target. Copying an
        // input prefix for every signature made the corpus grow with every epoch.
        var kept = FuzzCorpus.SelectReplayed(entries.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value), candidate => candidate.Case);
        foreach (var candidate in kept)
        {
            if (candidate.RunDirectory == null) continue;
            if (ReferenceEquals(candidate.Case.TraceHash, PendingTraceHash))
            {
                candidate.Case = candidate.Case with
                {
                    TraceHash = TracePrefixHash(Path.Combine(candidate.RunDirectory, "trace.jsonl"), candidate.Case.Count)
                };
            }
            if (candidate.SourceInput == null || candidate.Case.InputFile == null) continue;
            var destination = Path.Combine(root, candidate.Case.InputFile);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            FuzzInputFormat.CopyPrefix(candidate.SourceInput, destination,
                InputLengthForStep(candidate.RunDirectory, candidate.Case.Count));
            candidate.Case = candidate.Case with { InputHash = FuzzInputFormat.Hash(destination) };
        }
        File.WriteAllLines(retained, kept.Select(candidate => System.Text.Json.JsonSerializer.Serialize(candidate.Case)));
        DeleteUnreferencedInputs(root, kept.Select(candidate => candidate.Case.InputFile));

        void Add(InterestingCandidate candidate)
        {
            var key = $"{candidate.Case.Target}:{candidate.Case.Seed}:" +
                (candidate.Case.Signature ?? candidate.Case.Count.ToString(CultureInfo.InvariantCulture));
            if (!entries.TryGetValue(key, out var retainedCandidate) ||
                candidate.Case.Count > retainedCandidate.Case.Count ||
                candidate.Case.Count == retainedCandidate.Case.Count &&
                CorpusFidelity(candidate.Case) > CorpusFidelity(retainedCandidate.Case))
            {
                entries[key] = candidate;
            }
        }
    }

    private static void DeleteUnreferencedInputs(string root, IEnumerable<string> referenced)
    {
        var directory = Path.Combine(root, "interesting-inputs");
        if (!Directory.Exists(directory)) return;
        var keep = new HashSet<string>(referenced.Where(path => path != null)
            .Select(path => Path.GetFullPath(Path.Combine(root, path))), StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(directory))
            if (!keep.Contains(Path.GetFullPath(file))) File.Delete(file);
    }

    /// <summary>Total bytes under <paramref name="directory"/>; files that vanish while counting are skipped.</summary>
    internal static long DirectorySize(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return total;
    }

    private static long InputLengthForStep(string directory, int count)
    {
        // Offsets and lengths are in the decoded word stream, whatever the file's encoding.
        var length = FuzzInputFormat.LogicalLength(Path.Combine(directory, "input.bin"));
        var binary = Path.Combine(directory, InputOffsetsFile);
        if (File.Exists(binary))
        {
            using var stream = new FileStream(binary, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // Step count + 1 starts at entry count; a run that ended at step count has no entry and keeps everything.
            var entry = (long)count * sizeof(long);
            if (stream.Length < entry + sizeof(long)) return length;
            stream.Position = entry;
            using var reader = new BinaryReader(stream);
            return reader.ReadInt64();
        }
        var offsets = Path.Combine(directory, LegacyInputOffsetsFile);
        if (!File.Exists(offsets)) return length;
        foreach (var line in File.ReadLines(offsets))
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.GetProperty("step").GetInt32() == count + 1)
                return document.RootElement.GetProperty("byteOffset").GetInt64();
        }
        return length;
    }

    private static string TracePrefixHash(string path, int count)
    {
        if (!File.Exists(path)) return null;
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var line in File.ReadLines(path))
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.GetProperty("step").GetInt32() > count) continue;
            hash.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static int CorpusFidelity(FuzzCorpusCase item) =>
        (item.InputFile == null ? 0 : 4) + (item.InputHash == null ? 0 : 2) +
        (item.TraceHash == null ? 0 : 1) + (item.DurationBound ? 1 : 0);

    internal static void MergeCoverageCorpus(IEnumerable<RunResult> results, string root)
    {
        Directory.CreateDirectory(root);
        var signaturesPath = Path.Combine(root, "coverage-signatures.txt");
        var corpusPath = Path.Combine(root, "coverage-corpus.jsonl");
        var signatures = File.Exists(signaturesPath)
            ? new HashSet<string>(File.ReadLines(signaturesPath), StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var cases = File.Exists(corpusPath) ? File.ReadAllLines(corpusPath).ToList() : new List<string>();

        foreach (var result in results.Where(item => item.Passed)
            .OrderBy(item => item.Target).ThenBy(item => item.Seed))
        {
            var path = Path.Combine(result.Directory, "coverage.xml");
            if (!File.Exists(path)) continue;
            var covered = ReadCoveredEngineRanges(path);
            var novel = covered.Count(signatures.Add);
            File.WriteAllText(Path.Combine(result.Directory, "coverage-novelty.json"),
                System.Text.Json.JsonSerializer.Serialize(
                    new { engineRanges = covered.Count, novelEngineRanges = novel }, JsonOptions));
            if (novel == 0) continue;
            var replay = ReadReplay(Path.Combine(result.Directory, "replay.json"));
            cases.Add(System.Text.Json.JsonSerializer.Serialize(new FuzzCorpusCase(replay.Target, replay.Seed, replay.Count,
                $"Added {novel} new LiteDB execution-coverage ranges.")));
        }

        File.WriteAllLines(signaturesPath, signatures.OrderBy(value => value, StringComparer.Ordinal));
        var boundedCases = cases.Distinct(StringComparer.Ordinal)
            .Select(line => new { Line = line, Case = System.Text.Json.JsonSerializer.Deserialize<FuzzCorpusCase>(line) })
            .Where(item => item.Case != null)
            .GroupBy(item => item.Case.Target, StringComparer.Ordinal)
            .SelectMany(group => group.TakeLast(8))
            .Select(item => item.Line);
        File.WriteAllLines(corpusPath, boundedCases);
    }

    private static HashSet<string> ReadCoveredEngineRanges(string path)
    {
        var document = XDocument.Load(path);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in document.Descendants("module")
            .Where(element => string.Equals((string)element.Attribute("name"), "LiteDB.dll", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var function in module.Descendants("function"))
            {
                var functionKey = $"{(string)function.Attribute("token")}:{(string)function.Attribute("type_name")}:{(string)function.Attribute("name")}";
                foreach (var range in function.Descendants("range")
                    .Where(element => !string.Equals((string)element.Attribute("covered"), "no", StringComparison.OrdinalIgnoreCase)))
                {
                    covered.Add($"{functionKey}:{(string)range.Attribute("source_id")}:{(string)range.Attribute("start_line")}:" +
                        $"{(string)range.Attribute("start_column")}:{(string)range.Attribute("end_line")}:{(string)range.Attribute("end_column")}");
                }
            }
        }
        return covered;
    }

    private static FuzzReplay Replay(FuzzContext context, Exception error)
    {
        var count = context.DurationBound ? Math.Max(1, context.Steps) : context.Count;
        return new FuzzReplay(context.Target, context.Seed, count, context.DurationBound,
            context.RequestedDuration?.TotalSeconds, error == null ? null : FailureIdentity.Get(error),
            "input.bin", context.Input.Hash(), context.TraceHash());
    }

    private static void CopyRegisteredFiles(FuzzContext context)
    {
        foreach (var source in context.Files.Where(File.Exists))
        {
            var target = Path.Combine(context.DirectoryPath, "state-" + Path.GetFileName(source));
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.Ordinal)) File.Copy(source, target, true);
        }
    }

    private static string Git(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch { return null; }
    }

    private static string Safe(string text) => new(text.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_').ToArray());

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private sealed class InterestingCandidate
    {
        internal InterestingCandidate(FuzzCorpusCase item, string sourceInput, string runDirectory)
        {
            Case = item;
            SourceInput = sourceInput;
            RunDirectory = runDirectory;
        }

        internal FuzzCorpusCase Case { get; set; }
        internal string SourceInput { get; }
        internal string RunDirectory { get; }
    }
}
