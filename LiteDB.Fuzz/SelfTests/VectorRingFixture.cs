using LiteDB.Engine;
using LiteDB.Fuzz.Targets;
using LiteDB.Vector;

namespace LiteDB.Fuzz.SelfTests;

/// <summary>
/// Oracle self-test fixtures for the vector checks: single-level, two-dimensional cosine vectors on
/// a ring, in the collection and index the vector target uses, whose level-zero links are rewritten
/// on the checkpointed file so the graph does not depend on construction heuristics. Unless a shape
/// says otherwise, links are reciprocal and every node is reachable from the root.
/// </summary>
internal static class VectorRingFixture
{
    internal const int Count = 72;

    internal enum Shape
    {
        /// <summary>72 vectors five degrees apart, each linked two steps either way: searchable.</summary>
        Closed,
        /// <summary>No link between the last and the first vector: the far end is a detour no search follows.</summary>
        Open,
        /// <summary>Closed, but id 36 hangs off a level-one link only.</summary>
        UpperLevelOnly,
        /// <summary>Closed, but id 36 is linked only to the vector opposite it on the ring.</summary>
        OneFarLink,
        /// <summary>Closed, but only id 68 links ids 67 and 69: deleting it must not hide id 67.</summary>
        Bridged,
        /// <summary>
        /// A ring of ids 2..70 at 10..350 degrees, entered at id 18. Id 100 (0 degrees) is the only link
        /// between id 101 and id 103, and the only link of id 105. After its delete no candidate can
        /// take a link to id 103: the index counts it as not re-linked.
        /// </summary>
        Stranded,
        /// <summary>Closed, but id 11 does not link back to id 10: deleting id 10 defers repair.</summary>
        Asymmetric,
        /// <summary>Closed, but ids 36 and 37 have two levels while the root has one.</summary>
        RootBelowTop
    }

    internal static void Create(string filename, Shape shape)
    {
        var angles = new Dictionary<int, double>();
        var links = new Dictionary<int, List<int>>();
        void Link(int left, int right)
        {
            links[left].Add(right);
            links[right].Add(left);
        }
        var stranded = shape == Shape.Stranded;
        var ring = stranded ? Enumerable.Range(2, 69).ToArray() : Enumerable.Range(1, Count).ToArray();
        foreach (var id in ring)
        {
            angles.Add(id, 5d * id);
            links.Add(id, new List<int>());
        }
        for (var i = 0; i < ring.Length; i++)
        {
            for (var step = 1; step <= 2; step++)
            {
                if ((stranded || shape == Shape.Open) && i + step >= ring.Length) continue;
                Link(ring[i], ring[(i + step) % ring.Length]);
            }
        }
        if (stranded)
        {
            foreach (var extra in new Dictionary<int, double> { [100] = 0, [101] = 4, [103] = 356, [105] = 180.5 })
            {
                angles.Add(extra.Key, extra.Value);
                links.Add(extra.Key, new List<int>());
            }
            foreach (var near in new[] { 103, 101, 105 }) Link(100, near);
            for (var i = 0; i < 7; i++)
            {
                Link(101, 2 + i);
                Link(103, 70 - 3 * i);
            }
        }
        void Unlink(int left, int right)
        {
            links[left].Remove(right);
            links[right].Remove(left);
        }
        if (shape == Shape.Bridged) Unlink(67, 69);
        if (shape == Shape.Asymmetric) links[11].Remove(10);
        if (shape is Shape.UpperLevelOnly or Shape.OneFarLink)
        {
            foreach (var other in links[36].ToArray()) Unlink(36, other);
            if (shape == Shape.OneFarLink) Link(36, Count);
        }
        Write(filename, angles, links, stranded ? 18 : 1, shape is Shape.UpperLevelOnly or Shape.RootBelowTop ? new[] { 36, 37 } : null);
    }

    // Insert the root first (single-level nodes never replace it), then install the links by id.
    private static void Write(string filename, Dictionary<int, double> angles, Dictionary<int, List<int>> links,
        int root, int[] upper)
    {
        static float[] Vector(double degrees) => new[]
        {
            (float)Math.Cos(degrees * Math.PI / 180d), (float)Math.Sin(degrees * Math.PI / 180d)
        };
        var previous = VectorIndexService.LevelRandomFactory;
        VectorIndexService.LevelRandomFactory = () => new SingleLevel();
        try
        {
            using var db = new LiteDatabase(filename);
            var rows = db.GetCollection<VectorFuzzer.VectorDocument>("vectors");
            rows.EnsureIndex("embedding_idx", BsonExpression.Create("$.Embedding"),
                new VectorIndexOptions(2, VectorDistanceMetric.Cosine));
            foreach (var id in angles.Keys.OrderBy(id => id == root ? int.MinValue : id))
                rows.Insert(new VectorFuzzer.VectorDocument { Id = id, Embedding = Vector(angles[id]) });
            db.Checkpoint();
        }
        finally
        {
            VectorIndexService.LevelRandomFactory = previous;
        }

        using var stream = new FileStream(filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var pages = new List<(byte[] Bytes, VectorIndexPage Page)>();
        for (uint id = 0; id < stream.Length / Constants.PAGE_SIZE; id++)
        {
            var bytes = new byte[Constants.PAGE_SIZE];
            stream.ReadExactly(bytes);
            var buffer = new PageBuffer(bytes, 0, checked((int)id + 1));
            if (BasePage.ReadPage<BasePage>(buffer).PageType == PageType.VectorIndex)
                pages.Add((bytes, BasePage.ReadPage<VectorIndexPage>(buffer)));
        }
        // A node is recognised by its stored direction, in tenths of a degree.
        static int Direction(float[] vector) =>
            (int)Math.Round((Math.Atan2(vector[1], vector[0]) * 180d / Math.PI + 360d) % 360d * 10d) % 3600;
        var ids = angles.ToDictionary(pair => Direction(Vector(pair.Value)), pair => pair.Key);
        var nodes = pages.SelectMany(page => page.Page.GetNodes()).ToDictionary(node => ids[Direction(node.ReadVector())]);
        if (nodes.Count != angles.Count) throw new InvalidOperationException("The ring fixture lost a vector node.");
        foreach (var pair in links)
            nodes[pair.Key].SetNeighbors(0, pair.Value.Select(id => nodes[id].Position).ToArray());
        if (upper != null)
        {
            nodes[upper[0]].SetLevelCount(2);
            nodes[upper[1]].SetLevelCount(2);
            nodes[upper[0]].SetNeighbors(1, new[] { nodes[upper[1]].Position });
            nodes[upper[1]].SetNeighbors(1, new[] { nodes[upper[0]].Position });
        }
        foreach (var page in pages)
        {
            // The engine opens these files again: keep each rewritten page's checksum valid.
            var slice = new BufferSlice(page.Bytes, 0, Constants.PAGE_SIZE);
            if (slice[BasePage.P_PAGE_FORMAT] == PageChecksum.Checksummed) PageChecksum.Write(slice);
            stream.Position = (long)page.Page.PageID * Constants.PAGE_SIZE;
            stream.Write(page.Bytes);
        }
        stream.Flush(true);
    }

    private sealed class SingleLevel : Random
    {
        public override double NextDouble() => 0.75d;
    }
}
