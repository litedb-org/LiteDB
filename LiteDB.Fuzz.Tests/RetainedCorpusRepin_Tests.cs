using System.Text.Json;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// A retained interesting case pins the trace its recording build produced. After a declared generation-contract
/// change (Corpus/generation-contracts.json) for its target, it replays once without that pin, keeps its input
/// pin and every oracle, and only a passing replay is re-pinned. Anything else still fails as contract drift.
/// </summary>
public sealed class RetainedCorpusRepin_Tests
{
    private const string Bogus = "0000000000000000000000000000000000000000000000000000000000000000";

    [Fact]
    public void The_shipped_registry_is_valid_and_only_older_cases_of_listed_targets_are_stale()
    {
        var contracts = FuzzCorpusRepin.LoadContracts(
            Path.Combine(AppContext.BaseDirectory, "Corpus", "generation-contracts.json"));
        Assert.NotEmpty(contracts);
        Assert.Equal(contracts.Max(item => item.Version), FuzzCorpusRepin.Current);
        Assert.All(contracts, item => Assert.True(File.Exists(Path.Combine(RepositoryRoot(), item.Decision)),
            $"decision {item.Decision} of {item.Id} does not exist"));

        var change = new FuzzGenerationContract(2, "change", new[] { "wal" }, "reason", "decision");
        var older = new FuzzCorpusCase("wal", 1, 5, "r", TraceHash: Bogus, GenerationContract: 1);
        Assert.Same(change, FuzzCorpusRepin.StaleContract(older, new[] { change }));
        Assert.Null(FuzzCorpusRepin.StaleContract(older with { GenerationContract = 2 }, new[] { change }));
        Assert.Null(FuzzCorpusRepin.StaleContract(older with { Target = "value" }, new[] { change }));
        Assert.Null(FuzzCorpusRepin.StaleContract(older with { TraceHash = null }, new[] { change }));
    }

    [Fact]
    public async Task A_stale_retained_case_of_a_listed_target_is_re_pinned_by_its_passing_replay()
    {
        var (root, recorded) = await RetainedCase("wal", Bogus);
        using (root)
        {
            Assert.Equal(0, await Program.Main(new[]
                { "--target", "wal", "--seed", "1", "--count", "1", "--max-artifact-mb", "0", "--artifact-dir", root.Path }));

            var repinned = Retained(root).Single(item => item.Seed == recorded.Seed);
            Assert.Equal(recorded.TraceHash, repinned.TraceHash);
            Assert.Equal(recorded.InputHash, repinned.InputHash);
            Assert.Equal(FuzzCorpusRepin.Current, repinned.GenerationContract);
            Assert.Equal(new[] { Bogus }, repinned.PreviousTraceHashes);
            var log = JsonDocument.Parse(Assert.Single(File.ReadAllLines(
                Path.Combine(root.Path, FuzzCorpusRepin.RepinnedFile)))).RootElement;
            Assert.Equal(Bogus, log.GetProperty("previousTraceHash").GetString());
            Assert.False(string.IsNullOrWhiteSpace(log.GetProperty("reason").GetString()));

            // Re-pinned, it is exact again: the next campaign replays it under its new pin and changes nothing.
            var before = File.ReadAllText(Path.Combine(root.Path, "interesting-corpus.jsonl"));
            Assert.Equal(0, await Program.Main(new[]
                { "--target", "wal", "--seed", "1", "--count", "1", "--max-artifact-mb", "0", "--artifact-dir", root.Path }));
            Assert.Equal(recorded.TraceHash, Retained(root).Single(item => item.Seed == recorded.Seed).TraceHash);
            Assert.Single(File.ReadAllLines(Path.Combine(root.Path, FuzzCorpusRepin.RepinnedFile)));
            Assert.Contains(recorded.TraceHash, before);
        }
    }

    [Theory]
    [InlineData("wal", true, false, "CORPUS_INPUT_CONTRACT_DRIFT")] // the input pin still applies
    [InlineData("wal", false, true, "CORPUS_TRACE_CONTRACT_DRIFT")] // recorded under the current contract
    [InlineData("value", false, false, "CORPUS_TRACE_CONTRACT_DRIFT")] // no declared change lists the target
    public async Task Every_other_drift_still_fails_and_nothing_is_re_pinned(
        string target, bool wrongInput, bool currentContract, string failureId)
    {
        var (root, recorded) = await RetainedCase(target, Bogus, wrongInput ? Bogus : null,
            currentContract ? FuzzCorpusRepin.Current : 0);
        using (root)
        {
            var corpus = Path.Combine(root.Path, "interesting-corpus.jsonl");
            var before = File.ReadAllText(corpus);
            Assert.NotEqual(0, await Program.Main(new[]
                { "--target", target, "--seed", "1", "--count", "1", "--max-artifact-mb", "0", "--artifact-dir", root.Path }));

            Assert.False(File.Exists(Path.Combine(root.Path, FuzzCorpusRepin.RepinnedFile)));
            Assert.Contains(before.Trim(), File.ReadAllText(corpus));
            var failure = Directory.EnumerateFiles(root.Path, "run.json", SearchOption.AllDirectories)
                .Select(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement)
                .Single(run => run.GetProperty("seed").GetInt32() == recorded.Seed);
            Assert.Equal(failureId, failure.GetProperty("failureId").GetString());
        }
    }

    /// <summary>Record a real count-bound run and retain it as an interesting case with the given pins.</summary>
    private static async Task<(ScratchDirectory Root, FuzzCorpusCase Recorded)> RetainedCase(string target,
        string traceHash, string inputHash = null, int contract = 0)
    {
        const int seed = 4242;
        const int count = 12;
        using var source = new ScratchDirectory();
        Assert.Equal(0, await Program.Main(new[]
        {
            "--target", target, "--seed", seed.ToString(), "--count", count.ToString(), "--max-artifact-mb", "0",
            "--artifact-dir", source.Path
        }));
        var run = Directory.EnumerateFiles(source.Path, "run.json", SearchOption.AllDirectories)
            .Single(path => JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("seed").GetInt32() == seed);
        var recorded = JsonDocument.Parse(File.ReadAllText(run)).RootElement;
        var root = new ScratchDirectory();
        var input = $"interesting-inputs/{target}-s{seed}-TEST.bin";
        Directory.CreateDirectory(Path.Combine(root.Path, "interesting-inputs"));
        File.Copy(Path.Combine(Path.GetDirectoryName(run)!, "input.bin"), Path.Combine(root.Path, input));
        var retained = new FuzzCorpusCase(target, seed, count, "Retained semantic-coverage signature TEST.",
            InputHash: inputHash ?? recorded.GetProperty("inputHash").GetString(), TraceHash: traceHash,
            InputFile: input, Signature: "TEST", GenerationContract: contract);
        File.WriteAllText(Path.Combine(root.Path, "interesting-corpus.jsonl"),
            System.Text.Json.JsonSerializer.Serialize(retained) + Environment.NewLine);
        return (root, retained with
        {
            InputHash = recorded.GetProperty("inputHash").GetString(),
            TraceHash = recorded.GetProperty("traceHash").GetString()
        });
    }

    private static IReadOnlyList<FuzzCorpusCase> Retained(ScratchDirectory root) =>
        File.ReadAllLines(Path.Combine(root.Path, "interesting-corpus.jsonl"))
            .Select(FuzzCorpus.ParseInteresting).Where(item => item != null).ToList();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "LiteDB.sln")) &&
               !Directory.Exists(Path.Combine(directory.FullName, ".git")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("repository root not found");
    }
}
