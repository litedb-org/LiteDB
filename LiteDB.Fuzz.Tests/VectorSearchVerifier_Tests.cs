using LiteDB.Fuzz.SelfTests;
using Xunit;

namespace LiteDB.Fuzz.Tests;

/// <summary>
/// The raw verifier must reject a vector graph whose links are all valid and reciprocal, with every
/// node reachable from the root, when the search still cannot return several stored vectors; and it
/// must accept the same vectors on a searchable graph. A single weakly attached vector is within
/// its quality floor: recorded in the metrics, not failed.
/// </summary>
public sealed class VectorSearchVerifier_Tests
{
    [Theory]
    [InlineData(nameof(VectorRingFixture.Shape.Closed), null)]
    [InlineData(nameof(VectorRingFixture.Shape.Open), "cannot find 4 of 72 stored vectors by their own value")]
    [InlineData(nameof(VectorRingFixture.Shape.UpperLevelOnly), "1 nodes unreachable from its root at level zero")]
    [InlineData(nameof(VectorRingFixture.Shape.OneFarLink), null)]
    public void Raw_validation_replays_the_search_for_every_stored_vector(string shape, string expected)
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
                Assert.Contains($"\"vectorHidden\":{(shape == nameof(VectorRingFixture.Shape.OneFarLink) ? 1 : 0)}", output.ToString());
            }
            else Assert.Contains(expected, Assert.Throws<FuzzFailureException>(() => CheckpointedFileVerifier.Run(options)).Message);
            Assert.Equal(before, File.ReadAllBytes(filename));
        }
        finally { Directory.Delete(root, true); }
    }
}
