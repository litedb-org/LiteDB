using LiteDB.Fuzz.SelfTests;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// Structure and quality are separate. The raw verifier rejects a vector node that only an
/// upper-level link reaches, whatever the search would find. Stored vectors the replayed search
/// does not return for their own value are counted in the metrics and never fail the integrity
/// verdict: links there are valid, reciprocal and root-reachable.
/// </summary>
public sealed class VectorSearchVerifier_Tests
{
    [Theory]
    [InlineData(nameof(VectorRingFixture.Shape.Closed), 0, null)]
    [InlineData(nameof(VectorRingFixture.Shape.Open), 4, null)]
    [InlineData(nameof(VectorRingFixture.Shape.OneFarLink), 1, null)]
    [InlineData(nameof(VectorRingFixture.Shape.Bridged), 0, null)]
    [InlineData(nameof(VectorRingFixture.Shape.UpperLevelOnly), 0, "1 nodes unreachable from its root at level zero")]
    [InlineData(nameof(VectorRingFixture.Shape.RootBelowTop), 0, "a root below its highest level")]
    public void Raw_validation_requires_level_zero_reachability_and_reports_hidden_vectors(string shape, int hidden, string expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "litedb-vector-oracle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var filename = Path.Combine(root, "ring.db");
            VectorRingFixture.Create(filename, Enum.Parse<VectorRingFixture.Shape>(shape));
            var before = File.ReadAllBytes(filename);
            var options = FuzzOptions.Parse(new[] { "--database", filename, "--artifact-dir", Path.Combine(root, "oracle") });
            if (expected == null)
            {
                var output = new StringWriter();
                var console = Console.Out;
                Console.SetOut(output);
                try { Assert.Equal(0, CheckpointedFileVerifier.Run(options)); }
                finally { Console.SetOut(console); }
                Assert.Contains("\"vectorSelfQueries\":72", output.ToString());
                Assert.Contains($"\"vectorHidden\":{hidden},", output.ToString());
            }
            else Assert.Contains(expected, Assert.Throws<FuzzFailureException>(() => CheckpointedFileVerifier.Run(options)).Message);
            Assert.Equal(before, File.ReadAllBytes(filename));
        }
        finally { Directory.Delete(root, true); }
    }
}
