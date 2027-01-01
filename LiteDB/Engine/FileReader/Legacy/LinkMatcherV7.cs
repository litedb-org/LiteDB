using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Finds the documents of _id index entries with a wrong link: other entries with a wrong link can lead to them
    /// </summary>
    internal sealed class LinkMatcherV7
    {
        private readonly PageReaderV7 _reader;
        private readonly IndexMapV7 _indexes;
        private readonly DataReaderV7 _data;
        private readonly ContentReaderV7 _contents;
        private readonly AccountV7 _account;
        private readonly IndexReaderV7 _nodes;

        public LinkMatcherV7(PageReaderV7 reader, IndexReaderV7 nodes, IndexMapV7 indexes, DataReaderV7 data, ContentReaderV7 contents, AccountV7 account)
        {
            _reader = reader;
            _nodes = nodes;
            _indexes = indexes;
            _data = data;
            _contents = contents;
            _account = account;
        }

        /// <summary>
        /// The key and the _id differ. If nothing else can own the document, the link is right, and one of the two ids is
        /// damaged. isExplained: the difference is one that v4 makes, so damage of other parts of the file is no doubt.
        /// </summary>
        public bool IsLinkRight(CollectionStateV7 state, PageV7 page, DataBlockV7 block, ContentV7 content, bool isExplained)
        {
            if (page.IsMisnamed || content.Bytes.IsDoubtful) return false;
            if (isExplained == false && page.IsBehindDamage(block)) return false;
            if (_indexes.IsContested(block.Position) || state.Returned.Contains(block.Place)) return false;

            // a wrong link in the block itself leads to a document whose own block can be unreadable
            if (_data.IsShared(block, isExplained == false)) return false;

            var owner = _indexes.GetOwner(state.Collection, page.PageID, true);

            return owner == DataOwnerV7.Same || (owner == DataOwnerV7.Likely && (isExplained || _indexes.IsIntact));
        }

        /// <summary>
        /// Documents that only entries of other documents lead to. Their page must certainly belong to the collection,
        /// or an entry of the collection must miss them.
        /// </summary>
        public IEnumerable<DataBlockV7> GetMisled(CollectionStateV7 state)
        {
            // many entries can lead to the same large document
            var places = new BlockSetV7();

            return state.Misled
                .Where(x => x.Loss == null && this.IsMisled(state, x.Block, state.IsMissing(x.Id)))
                .Select(x => x.Block)
                .Where(x => places.Add(x.Place));
        }

        private bool IsMisled(CollectionStateV7 state, DataBlockV7 block, bool isMissing)
        {
            if (_account.Blocks.Contains(block.Place)) return false;
            if (_contents.GetKnown(block)?.Bytes.IsDoubtful != false || _data.IsShared(block, true)) return false;

            var owner = _indexes.GetOwner(state.Collection, block.Position.PageID, true);

            // the page can be that of a lost collection, see RecoveryV7.GetPages
            return owner == DataOwnerV7.Same || (owner == DataOwnerV7.Likely && isMissing && _indexes.HasAllCollections);
        }

        /// <summary>
        /// Tell if an entry certainly leads to a wrong place. Otherwise its document can be there and be unreadable, and
        /// another one has its _id only because of damage.
        /// </summary>
        private bool IsLinkWrong(LossV7 loss)
        {
            if (loss.Error != null) return false;
            if (loss.IsPageLoss == false) return true;

            var pageID = loss.Node.DataBlock.PageID;

            // page 1 is reserved for the file locks of v4
            if (pageID < 2 || pageID >= Math.Max(_reader.FilePages, _reader.ExpectedPages)) return true;

            var page = _reader.ReadPage(pageID, out _);

            // the page is behind the end of a truncated file, or damaged
            if (page == null || page.Damage != null) return false;

            return page.PageType == PageV7.TYPE_DATA || page.PageType == PageV7.TYPE_COLLECTION ||
                (page.PageType == PageV7.TYPE_INDEX && page.Nodes.Count > 0);
        }

        /// <summary>
        /// Find the documents of entries with a wrong link. An entry that leads to a late document can have a right link and
        /// a damaged key or _id: its link is wrong only if that document belongs to another entry.
        /// </summary>
        /// <returns>Entries with a wrong link whose document was found, in the order of the index</returns>
        public List<LossV7> Match(CollectionStateV7 state)
        {
            var result = new List<LossV7>();

            if (state.Misses.Count == 0) return result;

            var keys = new HashSet<BsonValue>(state.Misses.Select(x => x.Node.ReadKey()).Where(x => x is object), IdComparerV7.Instance);
            var places = new BlockSetV7();
            var lates = new Candidates(state.Misled.Where(x => x.Loss != null));
            var misled = new Candidates(state.Misled.Where(x => x.Loss == null && keys.Contains(x.Id) && this.IsMisled(state, x.Block, true) && places.Add(x.Block.Place)));
            var undecided = new HashSet<LossV7>(state.Misled.Where(x => x.Loss != null).Select(x => x.Loss));

            var known = undecided.Count > 0 ? this.GetIdsOfOtherIndexes(state, keys) : null;

            foreach (var first in state.Misses.Where(x => undecided.Contains(x) == false && this.IsLinkWrong(x)))
            {
                // the entry that led to the found document has a wrong link too
                for (var loss = first; loss != null; loss = loss.Match?.Loss)
                {
                    // the _id of a document that comes late can be the damaged part
                    var late = known?.Contains(loss.Node.ReadKey()) == true ? null : lates.Find(loss);
                    var other = misled.Find(loss);

                    loss.Match = late == null || other?.Order < late.Order ? other : late;

                    if (loss.Match != null) loss.Match.IsMatched = true;
                }
            }

            MatchExchanged(state.Misled.Where(x => x.Loss != null), lates);

            // of several documents with the same _id, the first one belongs to the first entry
            result.AddRange(state.Misses.Where(x => x.Match != null));

            foreach (var group in result.GroupBy(x => x.Match.Id, IdComparerV7.Instance).Where(x => x.Skip(1).Any()).ToList())
            {
                var documents = new Queue<LateDocumentV7>(group.Select(x => x.Match).OrderBy(x => x.Order).ToList());

                foreach (var loss in group.ToList()) loss.Match = documents.Dequeue();
            }

            return result;
        }

        /// <summary>
        /// Get those of the ids whose document was not read yet, although an entry of another index leads to it
        /// </summary>
        private HashSet<BsonValue> GetIdsOfOtherIndexes(CollectionStateV7 state, HashSet<BsonValue> ids)
        {
            var result = new HashSet<BsonValue>(IdComparerV7.Instance);
            var done = new BlockSetV7();

            foreach (var document in state.Misled) done.Add(document.Block.Place);

            foreach (var node in _nodes.ReadSecondary(state.Collection))
            {
                var blocks = _reader.ReadPage(node.DataBlock.PageID, PageV7.TYPE_DATA, out _)?.FindBlocks(node.DataBlock.Index);

                if (blocks?.Count != 1 || _account.Blocks.Contains(blocks[0].Place)) continue;

                // an index can have thousands of entries for one document
                if (done.Add(blocks[0].Place) == false) continue;

                var owner = _indexes.GetOwner(state.Collection, node.DataBlock.PageID, true);

                if (owner != DataOwnerV7.Same && owner != DataOwnerV7.Likely) continue;

                var content = _contents.GetKnown(blocks[0]) ?? _contents.Read(blocks[0], null);

                // many blocks can name the same chain
                if (blocks[0].IsExtended) _contents.Remember(blocks[0], content);

                if (content.Error == null && content.Id is object && ids.Contains(content.Id)) result.Add(content.Id);
            }

            return result;
        }

        /// <summary>
        /// Decide which losses to report, when all documents were read
        /// </summary>
        public void CloseLosses(CollectionStateV7 state)
        {
            // two blocks with the same number make it uncertain which document an entry means. It is not lost if both arrived.
            foreach (var loss in state.Losses.Where(x => x.Primary == false && x.IsFound == false && x.IsPageLoss == false && x.Error == null))
            {
                var address = loss.Node.DataBlock;
                var blocks = _reader.ReadPage(address.PageID, PageV7.TYPE_DATA, out _)?.FindBlocks(address.Index);

                loss.IsFound = blocks?.Count > 0 && blocks.All(x => state.Returned.Contains(x.Place) || _account.Replaced.Contains(x.Place));
            }

            foreach (var loss in state.Losses.Where(x => x.IsFound == false && x.Block != null)) _account.Blocks.Add(loss.Block.Place);
        }

        /// <summary>
        /// Find links that were exchanged: each entry leads to the document of the next one
        /// </summary>
        private static void MatchExchanged(IEnumerable<LateDocumentV7> documents, Candidates lates)
        {
            var path = new List<LateDocumentV7>();
            var onPath = new HashSet<LateDocumentV7>();
            var done = new HashSet<LateDocumentV7>();

            foreach (var first in documents)
            {
                if (first.IsMatched || done.Contains(first)) continue;

                path.Add(first);
                onPath.Add(first);

                while (path.Count > 0)
                {
                    var last = path[path.Count - 1];
                    var next = lates.Find(last.Loss, done);

                    if (next == null)
                    {
                        // no document has the key of this entry, so it is in no exchange. Another one with its _id can be.
                        done.Add(last);
                        onPath.Remove(last);
                        path.RemoveAt(path.Count - 1);
                    }
                    else if (onPath.Add(next))
                    {
                        path.Add(next);
                    }
                    else
                    {
                        var start = path.LastIndexOf(next);

                        for (var i = start; i < path.Count; i++)
                        {
                            path[i].Loss.Match = i + 1 < path.Count ? path[i + 1] : next;
                            path[i].IsMatched = true;
                            onPath.Remove(path[i]);
                        }

                        path.RemoveRange(start, path.Count - start);
                    }
                }
            }
        }

        /// <summary>
        /// Documents by their _id, in the order of the index
        /// </summary>
        private sealed class Candidates
        {
            private readonly Dictionary<BsonValue, Queue<LateDocumentV7>> _documents;

            public Candidates(IEnumerable<LateDocumentV7> documents)
            {
                _documents = documents.GroupBy(x => x.Id, IdComparerV7.Instance).ToDictionary(x => x.Key, x => new Queue<LateDocumentV7>(x), IdComparerV7.Instance);
            }

            /// <summary>
            /// Get the first document with the key of the entry that belongs to no other entry yet
            /// </summary>
            public LateDocumentV7 Find(LossV7 loss, HashSet<LateDocumentV7> except = null)
            {
                var key = loss.Node.ReadKey();

                if (key is null || _documents.TryGetValue(key, out var queue) == false) return null;

                while (queue.Count > 0 && (queue.Peek().IsMatched || except?.Contains(queue.Peek()) == true)) queue.Dequeue();

                return queue.Count > 0 ? queue.Peek() : null;
            }
        }
    }
}
