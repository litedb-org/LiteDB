using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal sealed partial class VectorIndexService
    {
        // Connectivity alone does not keep a removed node's neighbourhood
        // searchable. When the removed node was the only short link between two
        // of its neighbours, they stay connected through an arbitrarily long
        // detour that a best-first search never follows: every detour node is
        // farther from the target than the candidates it already holds.
        // Two former neighbours therefore get a direct link when the search
        // could not step from one towards the other (no remaining neighbour is
        // closer to it). Closest pairs first, add-only, in spare slots.
        // A link that is owed but has no spare slot must be replaced by a route
        // the search itself finds between the two; otherwise the result is null
        // and the caller defers repair. Planning reads at most M nodes and M*M
        // vectors, compares M*(M-1)/2 pairs, and runs two level-zero searches
        // for each owed link.
        private List<(PageAddress Left, PageAddress Right)> PlanLevelZeroShortcuts(
            VectorIndexMetadata metadata, IReadOnlyList<PageAddress> seeds, PageAddress removed,
            IReadOnlyList<(PageAddress Left, PageAddress Right)> bridges)
        {
            var shortcuts = new List<(PageAddress Left, PageAddress Right)>();
            if (seeds.Count < 2) return shortcuts;
            var cache = new Dictionary<PageAddress, float[]>();
            var links = new Dictionary<PageAddress, List<PageAddress>>();
            List<PageAddress> Links(PageAddress address)
            {
                if (!links.TryGetValue(address, out var planned))
                {
                    links.Add(address, planned = this.GetNode(address).GetNeighbors(0)
                        .Where(x => x != removed && !x.IsEmpty).ToList());
                    foreach (var bridge in bridges)
                    {
                        if (bridge.Left == address) planned.Add(bridge.Right);
                        if (bridge.Right == address) planned.Add(bridge.Left);
                    }
                }
                return planned;
            }
            double Distance(PageAddress left, PageAddress right) => NormalizeDistance(ComputeDistance(
                this.GetVector(metadata, left, cache), this.GetVector(metadata, right, cache), metadata.Metric, out _));
            bool Stuck(PageAddress from, PageAddress to, double direct) =>
                !Links(from).Any(next => Distance(next, to) < direct);
            var pairs = new List<(PageAddress Left, PageAddress Right, double Distance)>();
            for (var i = 0; i < seeds.Count; i++)
                for (var j = i + 1; j < seeds.Count; j++)
                    pairs.Add((seeds[i], seeds[j], Distance(seeds[i], seeds[j])));
            _snapshot.Safepoint();
            var owed = new List<(PageAddress Left, PageAddress Right)>();
            foreach (var pair in pairs.OrderBy(x => x.Distance))
            {
                // Undefined (zero cosine) vectors are never search results.
                if (double.IsPositiveInfinity(pair.Distance) || Links(pair.Left).Contains(pair.Right)) continue;
                if (!Stuck(pair.Left, pair.Right, pair.Distance) && !Stuck(pair.Right, pair.Left, pair.Distance)) continue;
                if (Links(pair.Left).Count >= VectorIndexNode.MaxNeighborsPerLevel ||
                    Links(pair.Right).Count >= VectorIndexNode.MaxNeighborsPerLevel)
                {
                    owed.Add((pair.Left, pair.Right));
                    continue;
                }
                Links(pair.Left).Add(pair.Right);
                Links(pair.Right).Add(pair.Left);
                shortcuts.Add((pair.Left, pair.Right));
            }
            foreach (var pair in owed)
            {
                if (!this.Reaches(pair.Left, pair.Right, Links, Distance) ||
                    !this.Reaches(pair.Right, pair.Left, Links, Distance)) return null;
            }
            return shortcuts;
        }

        // The level-zero search of a query for the target's own vector, started
        // at one node of the planned graph. It also succeeds when the result
        // list is full of candidates at least as close as the target itself:
        // duplicates and larger dot products legitimately displace it.
        private bool Reaches(PageAddress start, PageAddress target,
            Func<PageAddress, List<PageAddress>> links, Func<PageAddress, PageAddress, double> distance)
        {
            var results = new List<NodeDistance>();
            var candidates = new List<NodeDistance>();
            var visited = new HashSet<PageAddress> { start };
            var first = new NodeDistance(start, distance(start, target), double.NaN);
            results.Add(first);
            candidates.Add(first);
            while (candidates.Count > 0)
            {
                var index = GetMinimumIndex(candidates);
                var current = candidates[index];
                candidates.RemoveAt(index);
                if (results.Count >= DefaultEfSearch && current.Distance > results[results.Count - 1].Distance) continue;
                foreach (var neighbor in links(current.Address).ToArray())
                {
                    if (neighbor == target) return true;
                    if (!visited.Add(neighbor)) continue;
                    var candidate = new NodeDistance(neighbor, distance(neighbor, target), double.NaN);
                    if (InsertOrdered(results, candidate, DefaultEfSearch)) candidates.Add(candidate);
                }
                _snapshot.Safepoint();
            }
            var own = distance(target, target);
            return results.Count == DefaultEfSearch && results.All(x => x.Distance <= own);
        }
    }
}
