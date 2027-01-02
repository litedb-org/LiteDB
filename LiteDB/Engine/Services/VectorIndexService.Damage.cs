using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal sealed partial class VectorIndexService
    {
        /// <summary>
        /// Whether two reachable nodes name the same document. One of them then hides its own document from every search,
        /// and only the documents can tell which one.
        /// </summary>
        internal bool HasRepeatedDocument(VectorIndexMetadata metadata)
        {
            var visited = new HashSet<PageAddress> { metadata.Root };
            var pending = new Queue<PageAddress>(visited);
            var documents = new HashSet<PageAddress>();

            while (pending.Count > 0)
            {
                var node = this.GetNode(pending.Dequeue());

                if (!documents.Add(node.DataBlock)) return true;

                for (var level = 0; level < node.LevelCount; level++)
                {
                    foreach (var neighbor in node.GetNeighbors(level))
                    {
                        if (!neighbor.IsEmpty && visited.Add(neighbor)) pending.Enqueue(neighbor);
                    }
                }

                _snapshot.Safepoint();
            }

            return false;
        }

        /// <summary>
        /// The first block of a vector looks like the first block of a document. Only the length of the chain shows that a
        /// damaged address leads to a document, which must not be deleted.
        /// </summary>
        private void EnsureVectorData(PageAddress address, int dimensions)
        {
            if (!this.IsVectorData(address, new HashSet<int> { dimensions }))
            {
                ENSURE(false, "the data blocks at {0} are not a vector with {1} dimensions", address, dimensions);
            }
        }

        private bool IsVectorData(PageAddress address, HashSet<int> dimensions)
        {
            var maximum = dimensions.DefaultIfEmpty().Max() * (long)sizeof(float);
            long length = 0;

            foreach (var slice in this.GetVectorDataService().Read(address))
            {
                length += slice.Count;
                if (length > maximum) return false;
            }

            return length % sizeof(float) == 0 && dimensions.Contains((int)(length / sizeof(float)));
        }
    }
}
