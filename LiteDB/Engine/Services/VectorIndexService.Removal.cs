using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal sealed partial class VectorIndexService
    {
        // Removes the node and returns its witnesses: the former level-zero
        // neighbours a query finds now. The caller settles them once the whole
        // mutation is done (an update inserts the new vector first), because
        // either half can take away the path a witness was found through.
        private PageAddress[] RemoveNode(VectorIndexMetadata metadata, PageAddress address, VectorIndexNode node)
        {
            if (!this.CertifyIncomingLinks(address))
            {
                this.DeferRepair(metadata);
                return Array.Empty<PageAddress>();
            }
            node = this.GetNode(address);
            // A damaged link can repeat another one or lead back to the node itself
            var seeds = node.GetNeighbors(0).Where(x => x != address).Distinct().ToArray();
            var bridges = this.PlanLevelZeroRepair(seeds, address);
            if (bridges == null)
            {
                this.DeferRepair(metadata);
                return Array.Empty<PageAddress>();
            }
            // Every former neighbour a query finds now is a witness: the same
            // query must still find it once the mutation is done. Exposure
            // (FindExposedNeighbors) predicts which ones lose their path through
            // the removed node, but a new root or the insert of an update can
            // hide any of them (#3156), so none is left unchecked.
            var vectors = new Dictionary<PageAddress, float[]>();
            var witnesses = seeds.Where(seed => this.FindsOwnValue(metadata, seed, vectors)).ToArray();
#if DEBUG || TESTING
            if (SkipNeighborRepair) witnesses = Array.Empty<PageAddress>();
#endif
            // Planning can safepoint; never retain a borrowed node across it.
            node = this.GetNode(address);
            var start = PageAddress.Empty;

            for (var level = 0; level < node.LevelCount && start.IsEmpty; level++)
            {
                foreach (var neighbor in node.GetNeighbors(level))
                {
                    if (!neighbor.IsEmpty && neighbor != address)
                    {
                        start = neighbor;
                        break;
                    }
                }
            }

            for (var level = 0; level < node.LevelCount; level++)
            {
                foreach (var neighbor in node.GetNeighbors(level))
                {
                    if (neighbor.IsEmpty)
                    {
                        continue;
                    }

                    var neighborNode = this.GetNode(neighbor);
                    neighborNode.RemoveNeighbor(level, address);
                }
            }

            foreach (var bridge in bridges)
            {
                this.GetNode(bridge.Left).TryAddNeighbor(0, bridge.Right);
                this.GetNode(bridge.Right).TryAddNeighbor(0, bridge.Left);
            }

            if (metadata.Root == address)
            {
                metadata.Root = this.SelectNewRoot(metadata, address, start);
                _snapshot.CollectionPage.IsDirty = true;
                node = this.GetNode(address);
            }

            // Reconnection may safepoint and evict the original node buffer.
            this.ReleaseNode(metadata, this.GetNode(address));
            return witnesses;
        }

        // Re-link every witness the mutation hid. A re-link can drop a link
        // another witness was found through, so a pass that re-linked anything
        // is followed by one more; the count is judged at the end. Reads its
        // vectors afresh: an update can reuse the removed node's slot.
        private void SettleWitnesses(VectorIndexMetadata metadata, IReadOnlyList<PageAddress> witnesses)
        {
            if (witnesses.Count == 0 || this.IsRepairDeferred(metadata)) return;
            var vectors = new Dictionary<PageAddress, float[]>();
            var relinked = true;
            for (var pass = 0; pass < 2 && relinked; pass++)
            {
                relinked = false;
                foreach (var witness in witnesses)
                {
                    if (this.FindsOwnValue(metadata, witness, vectors)) continue;
                    this.Relink(metadata, witness, vectors);
                    relinked = true;
                }
            }
            // A hidden vector lowers recall for that vector only; the graph stays
            // valid, reciprocal and connected. Report it instead of deferring the
            // whole index to exact scans, as for vectors hidden by other causes.
            // The transaction collects them: only a commit counts and reports.
            var hidden = relinked ? witnesses.Count(witness => !this.FindsOwnValue(metadata, witness, vectors)) : 0;
            if (hidden > 0) _snapshot.AddVectorRelinkFailures(this.GetRepairIndex(metadata).Name, hidden);
        }

        private PageAddress SelectNewRoot(VectorIndexMetadata metadata, PageAddress removed, PageAddress start)
        {
            if (start.IsEmpty)
            {
                return PageAddress.Empty;
            }

            var best = PageAddress.Empty;
            byte bestLevel = 0;

            var visited = new HashSet<PageAddress>();
            var queue = new Queue<PageAddress>();
            queue.Enqueue(start);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (current == removed || !visited.Add(current))
                {
                    continue;
                }

                var node = this.GetNode(current);
                var levelCount = node.LevelCount;
                var neighbors = new List<PageAddress>();

                for (var level = 0; level < levelCount; level++)
                {
                    neighbors.AddRange(node.GetNeighbors(level));
                }

                if (best.IsEmpty || levelCount > bestLevel)
                {
                    best = current;
                    bestLevel = levelCount;
                }

                _snapshot.Safepoint();

                foreach (var neighbor in neighbors)
                {
                    if (!neighbor.IsEmpty && neighbor != removed)
                    {
                        queue.Enqueue(neighbor);
                    }
                }
            }

            return best;
        }

    }
}
