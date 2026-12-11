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
        // A former neighbour is exposed to that when the search could not step
        // from it towards another former neighbour, or back: no remaining or
        // planned neighbour is closer. Reads at most M nodes and M*M vectors and
        // compares M*(M-1)/2 pairs; the caller queries only the exposed ones.
        // Vectors do not change while a node is removed, so every step of one
        // repair shares one cache: a vector is read once, not once per search.
        private List<PageAddress> FindExposedNeighbors(VectorIndexMetadata metadata, IReadOnlyList<PageAddress> seeds,
            PageAddress removed, IReadOnlyList<(PageAddress Left, PageAddress Right)> bridges,
            Dictionary<PageAddress, float[]> cache)
        {
            var exposed = new List<PageAddress>();
            if (seeds.Count < 2) return exposed;
            var links = seeds.ToDictionary(seed => seed,
                seed => this.GetNode(seed).GetNeighbors(0).Where(x => x != removed && !x.IsEmpty).ToList());
            foreach (var bridge in bridges)
            {
                if (links.TryGetValue(bridge.Left, out var left)) left.Add(bridge.Right);
                if (links.TryGetValue(bridge.Right, out var right)) right.Add(bridge.Left);
            }
            double Distance(PageAddress left, PageAddress right) => NormalizeDistance(ComputeDistance(
                this.GetVector(metadata, left, cache), this.GetVector(metadata, right, cache), metadata.Metric, out _));
            bool Stuck(PageAddress from, PageAddress to, double direct) =>
                !links[from].Any(next => Distance(next, to) < direct);
            for (var i = 0; i < seeds.Count; i++)
            {
                for (var j = i + 1; j < seeds.Count; j++)
                {
                    var direct = Distance(seeds[i], seeds[j]);
                    if (!Stuck(seeds[i], seeds[j], direct) && !Stuck(seeds[j], seeds[i], direct)) continue;
                    if (!exposed.Contains(seeds[i])) exposed.Add(seeds[i]);
                    if (!exposed.Contains(seeds[j])) exposed.Add(seeds[j]);
                }
            }
            _snapshot.Safepoint();
            return exposed;
        }

        // The query a caller would run for this node's own vector: root descent,
        // then the level-zero search at the default exploration factor.
        private List<NodeDistance> SearchOwnVector(VectorIndexMetadata metadata, PageAddress address,
            Dictionary<PageAddress, float[]> cache, out double own)
        {
            var vector = this.GetVector(metadata, address, cache);
            own = NormalizeDistance(ComputeDistance(vector, vector, metadata.Metric, out _));
            if (metadata.Root.IsEmpty || double.IsPositiveInfinity(own)) return new List<NodeDistance>();
            var entry = metadata.Root;
            for (var level = this.GetNode(entry).LevelCount - 1; level > 0; level--)
                entry = this.GreedySearch(metadata, vector, entry, level, cache, null);
            return this.SearchLayer(metadata, vector, entry, 0, DefaultEfSearch, DefaultEfSearch, null, cache);
        }

        // True when that query returns the node among the candidates a bounded
        // Top-K can return, or that many candidates at least as close: equal
        // vectors and (dot product) larger ones legitimately displace it.
        // An undefined vector has no such query and is never hidden.
        private bool FindsOwnValue(VectorIndexMetadata metadata, PageAddress address, Dictionary<PageAddress, float[]> cache)
        {
            var found = this.SearchOwnVector(metadata, address, cache, out var own);
            return double.IsPositiveInfinity(own) || found.Any(x => x.Address == address) ||
                found.Count(x => x.Distance <= own) >= DefaultEfSearch / 4;
        }

        // Connect a hidden node the way insertion connects a new one: to a
        // candidate its own query reaches, closest first, with the insertion
        // rules for full neighbour lists. A link usually makes that query visit
        // the node, but making room in a full candidate can drop the very link
        // the query reached it through, so each link is checked by the query.
        // An attempt that does not help is undone, including the links dropped
        // to make room for it, before the next candidate is tried: a failed
        // re-link leaves the graph as it found it. At most 32 candidates, each
        // two link attempts and one query. False when the node stays hidden.
        private bool Relink(VectorIndexMetadata metadata, PageAddress address, Dictionary<PageAddress, float[]> cache)
        {
            foreach (var candidate in this.SearchOwnVector(metadata, address, cache, out _))
            {
                if (candidate.Address == address) continue;
                var own = this.GetNode(address).GetNeighbors(0).ToArray();
                var theirs = this.GetNode(candidate.Address).GetNeighbors(0).ToArray();
                this.ConnectLevelZero(metadata, candidate.Address, address, cache);
                if (!this.GetNode(address).HasNeighbor(0, candidate.Address))
                    this.ConnectLevelZero(metadata, address, candidate.Address, cache);
                if (!this.GetNode(address).HasNeighbor(0, candidate.Address)) continue;
                if (this.FindsOwnValue(metadata, address, cache)) return true;
                this.RestoreNeighbors(address, own);
                this.RestoreNeighbors(candidate.Address, theirs);
                _snapshot.Safepoint();
            }
            return false;
        }

        // Undo what a link attempt changed around one of its two ends: remove
        // the links it added, then give back the ones it dropped. The third
        // node of a dropped link kept its free slot, so both always fit.
        private void RestoreNeighbors(PageAddress address, PageAddress[] before)
        {
            var after = this.GetNode(address).GetNeighbors(0).ToArray();
            foreach (var added in after.Except(before))
            {
                this.GetNode(address).RemoveNeighbor(0, added);
                this.GetNode(added).RemoveNeighbor(0, address);
            }
            foreach (var dropped in before.Except(after))
            {
                this.GetNode(address).TryAddNeighbor(0, dropped);
                this.GetNode(dropped).TryAddNeighbor(0, address);
            }
        }
    }
}
