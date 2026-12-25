using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// A document of a v7 datafile that comes after all others, because its _id is damaged or another one has it as well
    /// </summary>
    internal sealed class LateDocumentV7
    {
        public DataBlockV7 Block;

        /// <summary>The entry that leads to it, if there is one</summary>
        public IndexNodeV7 Node;

        public bool Primary;

        /// <summary>Key of the entry, if the document has this _id</summary>
        public BsonValue Key;

        /// <summary>Otherwise the _id of the document, and what the entry itself misses</summary>
        public BsonValue Id;
        public LossV7 Loss;

        /// <summary>It is the document of another entry</summary>
        public bool IsMatched;

        /// <summary>
        /// Find the documents of entries with a wrong link. An entry whose link leads to a late document can have a right
        /// link and a damaged key or _id: its link is wrong only if that document belongs to another entry.
        /// </summary>
        /// <param name="losses">Entries that certainly have a wrong link</param>
        /// <param name="lates">Documents whose _id is not the key of the entry that leads to them</param>
        public static void Match(IEnumerable<LossV7> losses, List<LateDocumentV7> lates)
        {
            var documents = lates.GroupBy(x => x.Id).ToDictionary(x => x.Key, x => new Queue<LateDocumentV7>(x));

            foreach (var first in losses)
            {
                // the entry that led to the found document has a wrong link too
                for (var loss = first; loss != null;)
                {
                    loss.IsLinkWrong = true;
                    loss.Match = Find(documents, loss);

                    if (loss.Match == null) break;

                    loss.Match.IsMatched = true;
                    loss = loss.Match.Loss;
                }
            }

            // links that were exchanged: each entry leads to the document of the next one
            var visited = new HashSet<LateDocumentV7>();

            foreach (var first in lates)
            {
                var path = new List<LateDocumentV7>();
                var late = first;

                while (late != null && late.IsMatched == false && visited.Add(late))
                {
                    path.Add(late);
                    late = Find(documents, late.Loss);
                }

                var start = late == null ? -1 : path.IndexOf(late);

                for (var i = start; i >= 0 && i < path.Count; i++)
                {
                    path[i].Loss.IsLinkWrong = true;
                    path[i].Loss.Match = i + 1 < path.Count ? path[i + 1] : path[start];
                    path[i].IsMatched = true;
                }
            }
        }

        private static LateDocumentV7 Find(Dictionary<BsonValue, Queue<LateDocumentV7>> documents, LossV7 loss)
        {
            var key = loss.Node.ReadKey();

            if (key is null || documents.TryGetValue(key, out var queue) == false) return null;

            while (queue.Count > 0 && queue.Peek().IsMatched) queue.Dequeue();

            return queue.Count > 0 ? queue.Peek() : null;
        }
    }
}
