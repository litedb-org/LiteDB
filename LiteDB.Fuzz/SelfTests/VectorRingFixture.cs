using LiteDB.Engine;
using LiteDB.Vector;

namespace LiteDB.Fuzz.SelfTests;

/// <summary>
/// Oracle self-test fixture for the vector search verifier: 72 single-level, two-dimensional cosine
/// vectors five degrees apart, whose level-zero links are rewritten on the checkpointed file so the
/// graph does not depend on construction heuristics. Every variant keeps links reciprocal and every
/// node reachable from the root, so only the search checks can tell them apart.
/// </summary>
internal static class VectorRingFixture
{
    internal const int Count = 72;

    internal enum Shape
    {
        /// <summary>Each vector linked two steps either way round the whole ring: searchable.</summary>
        Closed,
        /// <summary>No link between the last and the first vector: the far end is a detour no search follows.</summary>
        Open,
        /// <summary>Closed, but one vector hangs off a level-one link only.</summary>
        UpperLevelOnly,
        /// <summary>Closed, but one vector is linked only to the vector opposite it on the ring.</summary>
        OneFarLink
    }

    internal static void Create(string filename, Shape shape)
    {
        var previous = VectorIndexService.LevelRandomFactory;
        VectorIndexService.LevelRandomFactory = () => new SingleLevel();
        try
        {
            using var db = new LiteDatabase(filename);
            var rows = db.GetCollection("vectors");
            rows.EnsureIndex("embedding_idx", BsonExpression.Create("$.embedding"),
                new VectorIndexOptions(2, VectorDistanceMetric.Cosine));
            for (var id = 1; id <= Count; id++)
            {
                var radians = id * 5d * Math.PI / 180d;
                rows.Insert(new BsonDocument
                {
                    ["_id"] = id,
                    ["embedding"] = new BsonValue(new[] { (float)Math.Cos(radians), (float)Math.Sin(radians) })
                });
            }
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
        // Ring position 1..72 from the stored direction; the first insert (position 1) is the root.
        var nodes = pages.SelectMany(page => page.Page.GetNodes()).ToDictionary(node =>
        {
            var vector = node.ReadVector();
            var degrees = Math.Atan2(vector[1], vector[0]) * 180d / Math.PI;
            return (int)Math.Round((degrees + 360d) % 360d / 5d) is var position && position == 0 ? Count : position;
        });
        if (nodes.Count != Count) throw new InvalidOperationException("The ring fixture lost a vector node.");
        var hanging = shape is Shape.UpperLevelOnly or Shape.OneFarLink ? 36 : 0;
        foreach (var pair in nodes)
        {
            var links = new List<PageAddress>();
            foreach (var step in new[] { -2, -1, 1, 2 })
            {
                var other = pair.Key + step;
                if (shape == Shape.Open && (other < 1 || other > Count)) continue;
                other = (other - 1 + Count) % Count + 1;
                if (pair.Key != hanging && other != hanging) links.Add(nodes[other].Position);
            }
            pair.Value.SetNeighbors(0, links);
        }
        if (shape == Shape.OneFarLink)
        {
            nodes[hanging].SetNeighbors(0, new[] { nodes[Count].Position });
            nodes[Count].SetNeighbors(0, nodes[Count].GetNeighbors(0).Append(nodes[hanging].Position).ToArray());
        }
        else if (hanging != 0)
        {
            nodes[hanging].SetLevelCount(2);
            nodes[hanging + 1].SetLevelCount(2);
            nodes[hanging].SetNeighbors(1, new[] { nodes[hanging + 1].Position });
            nodes[hanging + 1].SetNeighbors(1, new[] { nodes[hanging].Position });
        }
        foreach (var page in pages)
        {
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
