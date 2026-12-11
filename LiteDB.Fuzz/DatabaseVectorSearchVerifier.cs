using LiteDB.Engine;
using LiteDB.Vector;

namespace LiteDB.Fuzz;

// A structurally sound graph can still hide a stored vector from every query:
// reciprocal links and reachability from the root do not make a node reachable
// by the best-first search, which abandons a detour once its result list holds
// closer candidates. This replays that search (root descent, then the level-zero
// beam of the default exploration factor) on the raw pages for each stored
// vector's own value. The vector must come back among the results a bounded
// Top-K can return, unless that many candidates are at least as close
// (duplicates, or larger dot products).
// This is a quality floor, not an exact invariant. A graph of eight links per
// node searched with 32 candidates can lose one weakly attached vector when an
// unrelated insert displaces its only neighbour from the result list; a lost
// link between two neighbourhoods hides several at once. One hidden vector, or
// 2% of those queried, is recorded in the metrics; more fails.
internal static class DatabaseVectorSearchVerifier
{
    // Every node up to this count; an evenly spaced sample of this size beyond it.
    internal const int MaximumQueries = 2048;
    private const int ExplorationFactor = VectorIndexService.DefaultEfSearch;
    private const int Returned = ExplorationFactor / 4;

    internal static void Verify(FuzzContext context, CollectionIndex index, VectorIndexMetadata metadata,
        Dictionary<PageAddress, VectorIndexNode> nodes, Dictionary<PageAddress, DataBlock> dataBlocks)
    {
        // A deferred index answers queries from documents and retains its old graph.
        if (metadata.Root.IsEmpty || index.VectorRepairDeferred) return;
        var graph = Reach(metadata.Root, address => Enumerable.Range(0, nodes[address].LevelCount)
            .SelectMany(level => nodes[address].GetNeighbors(level)));
        var levelZero = Reach(metadata.Root, address => nodes[address].GetNeighbors(0));
        context.Check(levelZero.Count == graph.Count,
            $"Vector index {index.Name} has {graph.Count - levelZero.Count} nodes unreachable from its root at level zero.");

        var vectors = new Dictionary<PageAddress, float[]>();
        float[] Vector(PageAddress address)
        {
            if (!vectors.TryGetValue(address, out var vector))
                vectors.Add(address, vector = ReadVector(nodes[address], metadata, dataBlocks));
            return vector;
        }
        var ordered = graph.OrderBy(address => address.PageID).ThenBy(address => address.Index).ToArray();
        var stride = Math.Max(1, (ordered.Length + MaximumQueries - 1) / MaximumQueries);
        var hidden = new List<string>();
        for (var i = 0; i < ordered.Length; i += stride)
        {
            var own = Distance(Vector(ordered[i]), Vector(ordered[i]), metadata.Metric);
            // An undefined vector (zero under cosine) is never an index result.
            if (double.IsPositiveInfinity(own)) continue;
            var results = Search(metadata, nodes, Vector, Vector(ordered[i])).Take(Returned).ToArray();
            var tolerance = 1e-9 * Math.Max(1d, Math.Abs(own));
            if (results.Any(result => result.Address == ordered[i]) ||
                (results.Length == Returned && results.All(result => result.Distance <= own + tolerance))) continue;
            hidden.Add($"{ordered[i]} -> {nodes[ordered[i]].DataBlock}");
        }
        var queries = (ordered.Length + stride - 1) / stride;
        context.Metrics["vectorSelfQueries"] = queries;
        context.Metrics["vectorHidden"] = hidden.Count;
        context.Check(hidden.Count <= Math.Max(1, queries / 50),
            $"Vector index {index.Name} cannot find {hidden.Count} of {queries} stored vectors by their own value: " +
            string.Join(", ", hidden.Take(16)));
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
            var current = open.OrderBy(candidate => candidate.Distance).First();
            open.RemoveAt(open.FindIndex(candidate => candidate.Address == current.Address));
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
