using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using LiteDB.Fuzz.SelfTests;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// The nightly carries its retained corpus from one green night to the next through actions/cache (#3032).
/// A retained interesting case replays its recorded input, so the list and the inputs must travel together,
/// and a list restored without its inputs (a cache written before inputs were cached) must not crash.
/// </summary>
public sealed class NightlyCorpusCache_Tests
{
    /// <summary>What the workflow cached before this change: the list without the inputs it references.</summary>
    private static readonly string[] OldCachePaths =
    {
        "artifacts/fuzz/interesting-corpus.jsonl", "artifacts/fuzz/coverage-corpus.jsonl",
        "artifacts/fuzz/coverage-signatures.txt"
    };

    [Fact]
    public void Every_cache_of_the_retained_corpus_also_caches_its_inputs()
    {
        var caches = CachedPathSets();
        Assert.NotEmpty(caches);
        foreach (var paths in caches.Where(set => set.Contains("artifacts/fuzz/interesting-corpus.jsonl")))
            Assert.Contains("artifacts/fuzz/interesting-inputs", paths);
    }

    [Fact]
    public void The_corpus_is_saved_after_its_merge_also_on_a_red_night_under_a_versioned_key()
    {
        var steps = CacheSteps(out var lines);
        // No combined restore-and-save step: its save runs only after a green job.
        Assert.DoesNotContain(steps, step => step.Uses.StartsWith("actions/cache@", StringComparison.Ordinal));
        var restores = steps.Where(step => step.Uses.StartsWith("actions/cache/restore@", StringComparison.Ordinal)).ToList();
        var saves = steps.Where(step => step.Uses.StartsWith("actions/cache/save@", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, restores.Count); // nightly and campaign
        Assert.Equal(restores.Count, saves.Count);
        foreach (var (restore, save) in restores.Zip(saves))
        {
            Assert.True(restore.Line < save.Line);
            Assert.True(restore.Paths.SetEquals(save.Paths), "restore and save must carry the same paths");
            Assert.Equal(restore.Key, save.Key);
            Assert.Matches(@"^fuzz-corpus-v\d+-", restore.Key);
            Assert.StartsWith(restore.RestoreKeys, restore.Key, StringComparison.Ordinal);
            Assert.Matches(@"^fuzz-corpus-v\d+-", restore.RestoreKeys);
            // Saved whenever the harness finished its corpus merge, red or green; never otherwise.
            Assert.NotNull(save.If);
            Assert.Contains("always()", save.If);
            Assert.Contains($"hashFiles('artifacts/fuzz/{FuzzArtifacts.CorpusCompleteFile}') != ''", save.If);
            // After the step that runs the campaign into artifacts/fuzz.
            var campaign = Array.FindLastIndex(lines, save.Line, save.Line - restore.Line,
                line => line.Contains("--artifact-dir artifacts/fuzz", StringComparison.Ordinal));
            Assert.True(campaign > restore.Line, "the save step must follow the campaign");
        }
    }

    [Fact]
    public async Task A_campaign_marks_its_corpus_complete_only_after_its_final_merge_without_budget_stops()
    {
        using var green = new ScratchDirectory();
        Assert.Equal(0, await Program.Main(new[]
        {
            "--target", BudgetFillerSelfTestFuzzer.TargetName, "--seed", "3", "--count", "2",
            "--max-artifact-mb", "0", "--artifact-dir", green.Path
        }));
        Assert.True(File.Exists(Path.Combine(green.Path, FuzzArtifacts.CorpusCompleteFile)));

        // A budget-stopped campaign leaves no marker, and a stale one from an earlier campaign is cleared.
        using var stopped = new ScratchDirectory();
        File.WriteAllText(Path.Combine(stopped.Path, FuzzArtifacts.CorpusCompleteFile), "{}");
        File.WriteAllBytes(Path.Combine(stopped.Path, "retained.bin"), new byte[2 * 1024 * 1024]);
        Assert.NotEqual(0, await Program.Main(new[]
        {
            "--target", BudgetFillerSelfTestFuzzer.TargetName, "--seed", "3", "--count", "2",
            "--max-artifact-mb", "1", "--artifact-dir", stopped.Path
        }));
        Assert.False(File.Exists(Path.Combine(stopped.Path, FuzzArtifacts.CorpusCompleteFile)));
    }

    [Fact]
    public async Task A_restored_cache_replays_every_retained_case_from_its_input()
    {
        using var night = new ScratchDirectory();
        var expected = await RetainCases(night.Path);
        using var next = new ScratchDirectory();
        // The nightly's cache step (the campaign's caches the same paths).
        Restore(night.Path, next.Path, CachedPathSets().First(set => set.Contains("artifacts/fuzz/interesting-corpus.jsonl")));

        var restored = FuzzCorpus.LoadInteresting(next.Path);

        Assert.Equal(expected, restored.Count);
        Assert.All(restored, item => Assert.NotNull(item.InputFile));
        foreach (var item in restored) await Replay(item, next.Path);
        Assert.False(File.Exists(Path.Combine(next.Path, FuzzCorpus.DroppedInterestingFile)));
    }

    [Fact]
    public async Task A_cache_written_without_inputs_drops_those_cases_visibly_and_keeps_the_rest()
    {
        using var night = new ScratchDirectory();
        var expected = await RetainCases(night.Path);
        // A seed-replay case (no recorded input) from an older format stays replayable.
        File.AppendAllLines(Path.Combine(night.Path, "interesting-corpus.jsonl"), new[]
        {
            "{\"Target\":\"corpus-probe\",\"Seed\":5,\"step\":3,\"category\":\"c\",\"signature\":\"OLD\",\"features\":[]}"
        });
        using var next = new ScratchDirectory();
        Restore(night.Path, next.Path, OldCachePaths);

        var restored = FuzzCorpus.LoadInteresting(next.Path);

        var survivor = Assert.Single(restored);
        Assert.Null(survivor.InputFile);
        Assert.Equal(5, survivor.Seed);
        var dropped = File.ReadAllLines(Path.Combine(next.Path, FuzzCorpus.DroppedInterestingFile));
        Assert.Equal(expected, dropped.Length);
        Assert.All(dropped, line => Assert.Contains("input file missing", line));

        // The next merge no longer lists them, so the list and the inputs agree again.
        FuzzArtifacts.MergeInterestingCorpus(Array.Empty<RunResult>(), next.Path);
        Assert.Single(FuzzCorpus.LoadInteresting(next.Path));
        Assert.DoesNotContain(File.ReadAllLines(Path.Combine(next.Path, "interesting-corpus.jsonl")),
            line => line.Contains("interesting-inputs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_retained_old_format_input_replays_through_the_corpus_entry_point()
    {
        // A version 1 input (raw words) as cached before the compact format, with its v1 file hash pinned.
        using var root = new ScratchDirectory();
        const int seed = 77, steps = 6;
        string trace;
        using (var original = new FuzzContext("corpus-probe", seed, steps, null, Path.Combine(root.Path, "original"), true))
        {
            Probe(original);
            trace = original.TraceHash();
        }
        var words = new byte[steps * sizeof(uint)];
        var state = (uint)seed;
        for (var i = 0; i < steps; i++)
        {
            state = FuzzInputFormat.Next(state);
            BinaryPrimitives.WriteUInt32LittleEndian(words.AsSpan(i * sizeof(uint)), state);
        }
        Directory.CreateDirectory(Path.Combine(root.Path, "interesting-inputs"));
        File.WriteAllBytes(Path.Combine(root.Path, "interesting-inputs", "legacy.bin"), words);
        var item = new FuzzCorpusCase("corpus-probe", seed, steps, "legacy", Convert.ToHexString(SHA256.HashData(words)),
            trace, true, 30, "interesting-inputs/legacy.bin", "LEGACY");
        File.WriteAllText(Path.Combine(root.Path, "interesting-corpus.jsonl"),
            System.Text.Json.JsonSerializer.Serialize(item) + "\n");

        var restored = Assert.Single(FuzzCorpus.LoadInteresting(root.Path));
        await Replay(restored, root.Path);
    }

    /// <summary>One draw per step, traced and novel, like the corpus probes of FuzzReliability_Tests.</summary>
    private static void Probe(FuzzContext context)
    {
        var drawn = new List<int>();
        while (context.Next())
        {
            drawn.Add(context.Random.Next());
            context.Trace("state", drawn.ToArray());
            context.ObserveNovelty("state", context.Steps);
        }
    }

    /// <summary>A night that retains interesting cases (with inputs) for two seeds; returns how many.</summary>
    private static async Task<int> RetainCases(string root)
    {
        var results = new List<RunResult>();
        foreach (var seed in new[] { 71, 72 })
        {
            var run = Path.Combine(root, $"run-{seed}");
            using (var context = new FuzzContext("corpus-probe", seed, 4, null, run, true))
            {
                Probe(context);
                await FuzzArtifacts.WriteResultAsync(context, DateTimeOffset.UtcNow, null);
            }
            results.Add(new RunResult("corpus-probe", seed, run, true));
        }
        FuzzArtifacts.MergeInterestingCorpus(results, root);
        var retained = FuzzCorpus.LoadInteresting(root);
        Assert.Equal(2, retained.Count);
        return retained.Count;
    }

    /// <summary>The replay FuzzOptions.FromCorpus sets up must pass its pinned input and trace hashes.</summary>
    private static Task Replay(FuzzCorpusCase item, string root)
    {
        var options = FuzzOptions.FromCorpus(item, root);
        using var context = new FuzzContext(item.Target, options.Seed + 1000, options.Count, null,
            Path.Combine(root, "replay-" + Guid.NewGuid().ToString("N")), options.DurationReplay, options.InputFile);
        Probe(context);
        Assert.Equal(options.ExpectedInputHash, context.Input.Hash());
        Assert.Equal(options.ExpectedTraceHash, context.TraceHash());
        return Task.CompletedTask;
    }

    /// <summary>Copy what a cache with these paths would save from one night's artifact root into the next's.</summary>
    private static void Restore(string from, string to, IEnumerable<string> cachedPaths)
    {
        foreach (var cached in cachedPaths)
        {
            var relative = cached["artifacts/fuzz/".Length..];
            var source = Path.Combine(from, relative);
            var target = Path.Combine(to, relative);
            if (File.Exists(source))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
            }
            else if (Directory.Exists(source))
            {
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                {
                    var copy = Path.Combine(target, Path.GetRelativePath(source, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(file, copy);
                }
            }
        }
    }

    /// <summary>One actions/cache step of fuzz.yml: its action, paths, keys, condition and position.</summary>
    private sealed record CacheStep(string Uses, HashSet<string> Paths, string Key, string RestoreKeys, string If, int Line);

    /// <summary>The path lists of every actions/cache step in fuzz.yml.</summary>
    private static List<HashSet<string>> CachedPathSets() => CacheSteps(out _).Select(step => step.Paths).ToList();

    private static List<CacheStep> CacheSteps(out string[] lines)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, ".github", "workflows", "fuzz.yml")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var workflow = File.ReadAllLines(Path.Combine(directory.FullName, ".github", "workflows", "fuzz.yml"));
        lines = workflow;
        var steps = new List<CacheStep>();
        for (var i = 0; i < workflow.Length; i++)
        {
            var uses = Regex.Match(workflow[i], @"uses:\s*(actions/cache[^\s]*)");
            if (!uses.Success) continue;
            // The step's own lines: back to its "- " start, forward to the next step.
            var start = i;
            while (start > 0 && !workflow[start].TrimStart().StartsWith("- ", StringComparison.Ordinal)) start--;
            var end = i + 1;
            while (end < workflow.Length && !workflow[end].TrimStart().StartsWith("- ", StringComparison.Ordinal) &&
                !Regex.IsMatch(workflow[end], @"^\s{0,2}\S")) end++;
            string Value(string name) => workflow[start..end].Select(line => Regex.Match(line, $@"^\s+-?\s*{name}:\s*(.+)$"))
                .Where(match => match.Success).Select(match => match.Groups[1].Value.Trim()).FirstOrDefault();
            var paths = new HashSet<string>(StringComparer.Ordinal);
            var block = Array.FindIndex(workflow, start, end - start, line => Regex.IsMatch(line, @"^\s+path:\s*\|"));
            if (block >= 0)
            {
                var indent = -1;
                for (var j = block + 1; j < end; j++)
                {
                    var text = workflow[j].TrimStart();
                    var width = workflow[j].Length - workflow.Length;
                    if (text.StartsWith('#')) continue;
                    if (indent < 0) indent = width;
                    if (width != indent || text.Length == 0 || text.Contains(':')) break;
                    paths.Add(text.Trim());
                }
            }
            steps.Add(new CacheStep(uses.Groups[1].Value, paths, Value("key"), Value("restore-keys"), Value("if"), i));
        }
        return steps;
    }
}
