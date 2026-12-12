using LiteDB.Engine;
using LiteDB.Vector;

namespace LiteDB.Fuzz;

// Two different things about the level-zero graph a search runs on.
// Structure, exact: every node must be reachable from the root at level zero,
// where the search collects its results. An upper-level link alone does not
// make a node searchable.
// Quality, reported only: this replays the search (root descent, then the
// level-zero beam of the default exploration factor) on the raw pages for each
// stored vector's own value and counts the vectors it does not return among
// the results a bounded Top-K can return, unless that many candidates are at
// least as close (duplicates, or larger dot products). The count goes to the
// metrics. It is not part of the integrity verdict: this index does not promise
// it (issue #3156), and the property deletion does maintain is a delta the
// vector target checks around each mutation (VectorNeighborOracle).
internal static class DatabaseVectorSearchVerifier
{
    // Every node up to this count; an evenly spaced sample of this size beyond it.
    internal const int MaximumQueries = 2048;
    private const int ExplorationFactor = VectorIndexService.DefaultEfSearch;
    private const int Returned = ExplorationFactor / 4;

    internal static void Verify(FuzzContext context, CollectionIndex index, VectorIndexMetadata metadata,
        Dictionary<PageAddress, VectorIndexNode> nodes, Dictionary<PageAddress, DataBlock> dataBlocks)
    {
        // A flagged index answers from documents and no longer maintains its graph: the retained
        // nodes can belong to documents deleted since, so neither check applies to it. The vector
        // target fails on the flag itself.
        if (metadata.Root.IsEmpty || index.VectorRepairDeferred) return;
        var graph = Reach(metadata.Root, address => Enumerable.Range(0, nodes[address].LevelCount)
            .SelectMany(level => nodes[address].GetNeighbors(level)));
        var levelZero = Reach(metadata.Root, address => nodes[address].GetNeighbors(0));
        context.Check(levelZero.Count == graph.Count,
            $"Vector index {index.Name} has {graph.Count - levelZero.Count} nodes unreachable from its root at level zero.");
        // Queries descend from the root's top level; insertion and root reselection keep the root there.
        context.Check(nodes[metadata.Root].LevelCount == graph.Max(address => nodes[address].LevelCount),
            $"Vector index {index.Name} has a root below its highest level.");

        var vectors = new Dictionary<PageAddress, float[]>();
        float[] Vector(PageAddress address)
        {
            if (!vectors.TryGetValue(address, out var vector))
                vectors.Add(address, vector = ReadVector(nodes[address], metadata, dataBlocks));
            return vector;
        }
        var ordered = graph.OrderBy(address => address.PageID).ThenBy(address => address.Index).ToArray();
        var stride = Math.Max(1, (ordered.Length + MaximumQueries - 1) / MaximumQueries);
        var hidden = 0;
        for (var i = 0; i < ordered.Length; i += stride)
        {
            var own = Distance(Vector(ordered[i]), Vector(ordered[i]), metadata.Metric);
            // An undefined vector (zero under cosine) is never an index result.
            if (double.IsPositiveInfinity(own)) continue;
            var results = Search(metadata, nodes, Vector, Vector(ordered[i])).Take(Returned).ToArray();
            var tolerance = 1e-9 * Math.Max(1d, Math.Abs(own));
            if (results.Any(result => result.Address == ordered[i]) ||
                (results.Length == Returned && results.All(result => result.Distance <= own + tolerance))) continue;
            hidden++;
        }
        context.Metrics["vectorSelfQueries"] = (ordered.Length + stride - 1) / stride;
        context.Metrics["vectorHidden"] = hidden;
        context.Metrics["vectorHiddenMax"] = Math.Max(hidden,
            context.Metrics.TryGetValue("vectorHiddenMax", out var most) ? (int)most : 0);
    }

    private static List<(PageAddress Address, double Distance)> Search(VectorIndexMetadata metadata,
        Dictionary<PageAddress, VectorIndexNode> nodes, Func<PageAddress, float[]> vector, float[] target)
    {
        double Score(PageAddress address) => Distance(vector(address), target, metadata.Metric);
        var entry = metadata.Root;
        for (var level = nodes[entry].LevelCount - 1; level > 0; level--)
        {
            for (var improved = true; improved;)
            {
                improved = false;
                foreach (var neighbor in nodes[entry].GetNeighbors(level))
                {
                    if (Score(neighbor) >= Score(entry)) continue;
                    entry = neighbor;
                    improved = true;
                }
            }
        }
        // Best first: expand the closest open candidate until none can improve
        // a full result list. Later candidates never displace an equal earlier one.
        var results = new List<(PageAddress Address, double Distance)> { (entry, Score(entry)) };
        var open = new List<(PageAddress Address, double Distance)>(results);
        var seen = new HashSet<PageAddress> { entry };
        while (open.Count != 0)
        {
            var next = 0;
            for (var i = 1; i < open.Count; i++)
                if (open[i].Distance < open[next].Distance) next = i;
            var current = open[next];
            open.RemoveAt(next);
            if (results.Count >= ExplorationFactor && current.Distance > results[^1].Distance) continue;
            foreach (var neighbor in nodes[current.Address].GetNeighbors(0))
            {
                if (!seen.Add(neighbor)) continue;
                var candidate = (Address: neighbor, Distance: Score(neighbor));
                var position = results.FindIndex(result => candidate.Distance < result.Distance);
                if (position < 0 && results.Count >= ExplorationFactor) continue;
                results.Insert(position < 0 ? results.Count : position, candidate);
                if (results.Count > ExplorationFactor) results.RemoveAt(results.Count - 1);
                open.Add(candidate);
            }
        }
        return results;
    }

    private static HashSet<PageAddress> Reach(PageAddress root, Func<PageAddress, IEnumerable<PageAddress>> links)
    {
        var reached = new HashSet<PageAddress> { root };
        var pending = new Queue<PageAddress>(reached);
        while (pending.Count != 0)
            foreach (var neighbor in links(pending.Dequeue()))
                if (reached.Add(neighbor)) pending.Enqueue(neighbor);
        return reached;
    }

    private static double Distance(float[] candidate, float[] target, VectorDistanceMetric metric)
    {
        var distance = VectorIndexService.ComputeDistance(candidate, target, metric, out _);
        return double.IsNaN(distance) ? double.PositiveInfinity : distance;
    }

    private static float[] ReadVector(VectorIndexNode node, VectorIndexMetadata metadata,
        Dictionary<PageAddress, DataBlock> dataBlocks)
    {
        if (node.HasInlineVector) return node.ReadVector();
        var bytes = new byte[metadata.Dimensions * sizeof(float)];
        var offset = 0;
        for (var address = node.ExternalVector; !address.IsEmpty; address = dataBlocks[address].NextBlock)
        {
            var buffer = dataBlocks[address].Buffer;
            Buffer.BlockCopy(buffer.Array, buffer.Offset, bytes, offset, buffer.Count);
            offset += buffer.Count;
        }
        var vector = new float[metadata.Dimensions];
        Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
        return vector;
    }
}
