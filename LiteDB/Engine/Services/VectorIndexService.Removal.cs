using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal sealed partial class VectorIndexService
    {
        private void RemoveNode(VectorIndexMetadata metadata, PageAddress address, VectorIndexNode node)
        {
            if (!this.CertifyIncomingLinks(address))
            {
                this.DeferRepair(metadata);
                return;
            }
            node = this.GetNode(address);
            var seeds = node.GetNeighbors(0).ToArray();
            var bridges = this.PlanLevelZeroRepair(seeds, address);
            if (bridges == null)
            {
                this.DeferRepair(metadata);
                return;
            }
            // Each exposed neighbour a query finds now is a witness: the same
            // query must still find it once the node is gone.
            var vectors = new Dictionary<PageAddress, float[]>();
            var witnesses = this.FindExposedNeighbors(metadata, seeds, address, bridges, vectors)
                .Where(seed => this.FindsOwnValue(metadata, seed, vectors)).ToArray();
            // Planning can safepoint; never retain a borrowed node across it.
            node = this.GetNode(address);
            var start = PageAddress.Empty;

            for (var level = 0; level < node.LevelCount && start.IsEmpty; level++)
            {
                foreach (var neighbor in node.GetNeighbors(level))
                {
                    if (!neighbor.IsEmpty)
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

            foreach (var witness in witnesses)
            {
                if (this.FindsOwnValue(metadata, witness, vectors)) continue;
                if (this.Relink(metadata, witness, vectors) && this.FindsOwnValue(metadata, witness, vectors)) continue;
                // The graph is still valid and reciprocal, but it hides a stored
                // vector: answer from documents until the index is reconstructed.
                this.DeferRepair(metadata);
                break;
            }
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
