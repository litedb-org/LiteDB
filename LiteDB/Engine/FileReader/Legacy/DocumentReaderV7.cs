using System;
using System.Collections.Generic;
using System.Linq;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads the documents of a v7 datafile through the entries of its indexes. Keeps account of every data block:
    /// each is returned once, or there is a report that names it.
    /// </summary>
    internal sealed class DocumentReaderV7
    {
        /// <summary>
        /// Progress of the collection that is being read
        /// </summary>
        private sealed class State
        {
            public string Collection;
            public BlockSetV7 Returned = new BlockSetV7();
            public HashSet<uint> Chains = new HashSet<uint>();
            public BlockSetV7 LostAddresses = new BlockSetV7();
            public List<LossV7> Losses = new List<LossV7>();
            public long Count;

            // entries of the _id index by the data page they lead to, for the damaged pages only
            public Dictionary<uint, List<IndexNodeV7>> Entries = new Dictionary<uint, List<IndexNodeV7>>();
        }

        private readonly PageReaderV7 _reader;
        private readonly DataReaderV7 _data;
        private readonly ContentReaderV7 _contents;
        private readonly IndexMapV7 _indexes;
        private readonly ReportV7 _report;

        // blocks that were returned as document or reported as lost, by their place in the page
        private readonly BlockSetV7 _accounted = new BlockSetV7();

        // first extend page => first document that was returned from it
        private readonly Dictionary<uint, AddressV7> _chains = new Dictionary<uint, AddressV7>();

        private readonly HashSet<uint> _damagedPages = new HashSet<uint>();
        private readonly Dictionary<uint, int> _searches = new Dictionary<uint, int>();

        public DocumentReaderV7(PageReaderV7 reader, IndexMapV7 indexes, ReportV7 report)
        {
            _reader = reader;
            _indexes = indexes;
            _report = report;
            _data = new DataReaderV7(reader);
            _contents = new ContentReaderV7(_data);
        }

        /// <summary>
        /// Get all documents of a collection: those that its _id index names, and if some are missing
        /// there, those that its other indexes still name. Documents come in the order of the _id index, as v4 lists
        /// them: the upgrade keeps the first of several documents with an equal _id (see <see cref="RebuildDuplicates"/>).
        /// </summary>
        public IEnumerable<BsonDocument> Read(string collection, long documentCount)
        {
            var state = new State { Collection = collection };

            foreach (var node in this.ReadNodesInOrder(_indexes.GetPrimaryPages(collection), _indexes.GetPrimaryHead(collection)))
            {
                var doc = this.ReadPrimary(state, node);

                if (doc != null) yield return doc;
            }

            // v4 counts the documents of each collection
            if (state.Count != documentCount || state.Losses.Count > 0)
            {
                // entries of the _id index whose document can still arrive through another index
                var missing = new Dictionary<BsonValue, LossV7>();

                foreach (var loss in state.Losses)
                {
                    var key = loss.Node.ReadKey();

                    if (key != null) missing[key] = loss;
                }

                foreach (var node in this.ReadNodes(_indexes.GetSecondaryPages(collection)))
                {
                    var doc = this.ReadSecondary(state, node, missing);

                    if (doc != null) yield return doc;
                }
            }

            LossV7.Report(state.Losses, state.Collection, _report);

            if (state.Count < documentCount)
            {
                _report.AddCount(collection, documentCount, state.Count);
            }
        }

        /// <summary>
        /// Read all index entries that have a document (the first and the last entry of an index have none)
        /// </summary>
        private IEnumerable<IndexNodeV7> ReadNodes(IEnumerable<uint> indexPages)
        {
            foreach (var pageID in indexPages)
            {
                foreach (var node in _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _).Nodes)
                {
                    if (node.DataBlock.IsEmpty == false) yield return node;
                }
            }
        }

        /// <summary>
        /// Read the same entries as ReadNodes: first along the linked list of the index, which is the order v4 uses,
        /// then those that a damaged list does not reach.
        /// </summary>
        private IEnumerable<IndexNodeV7> ReadNodesInOrder(IEnumerable<uint> indexPages, AddressV7 head)
        {
            var pages = indexPages.ToList();
            var allowed = new HashSet<uint>(pages);
            var visited = new BlockSetV7();
            var address = head;
            PageV7 page = null;

            // a damaged list can have a loop or lead into another index
            while (allowed.Contains(address.PageID))
            {
                if (page?.PageID != address.PageID) page = _reader.ReadPage(address.PageID, PageV7.TYPE_INDEX, out _);

                var node = page.FindNode(address.Index);

                if (node == null || visited.Add(address) == false) break;
                if (node.DataBlock.IsEmpty == false) yield return node;

                address = node.Next[0];
            }

            foreach (var pageID in pages)
            {
                page = _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _);

                foreach (var node in page.Nodes)
                {
                    // on a damaged page two entries can have the same address: only the first was visited
                    var done = visited.Contains(node.Position) && page.FindNode(node.Position.Index) == node;

                    if (done == false && node.DataBlock.IsEmpty == false) yield return node;
                }
            }
        }

        /// <summary>
        /// Read the document of an entry of the _id index. The key of the entry tells if it is the right one.
        /// </summary>
        private BsonDocument ReadPrimary(State state, IndexNodeV7 node)
        {
            var address = node.DataBlock;
            var page = this.ReadDataPage(state, node, true);

            if (page == null) return null;

            var key = node.ReadKey();
            var candidates = page.FindBlocks(address.Index);
            ContentV7 first = null;

            foreach (var block in candidates)
            {
                // two entries with the same key and the same block
                if (state.Returned.Contains(block.Place) && ContentReaderV7.IsSameKey(key, _contents.GetKnown(block)?.Id)) return null;

                var content = this.ReadContent(state, block, key);

                if (ContentReaderV7.IsSameKey(key, content.Id)) return this.ReturnConfirmed(state, node, block, content);

                _contents.Remember(block, content);
                first = first ?? content;
            }

            var moved = this.FindByKey(state, page, key);

            if (moved != null)
            {
                _report.Add(state.Collection, page.PageID, PageType.Data, $"The document of {LossV7.Describe(node, true)} was read at place {moved.Place.Index + 1} of page {page.PageID}, because its index in the entry or in the page is damaged");

                return this.ReturnConfirmed(state, node, moved, this.ReadContent(state, moved, key));
            }

            if (first == null)
            {
                this.AddLoss(state, node, true, "there is no such data block", isPageLoss: true);
                return null;
            }

            if (first.Error != null)
            {
                foreach (var block in candidates) _accounted.Add(block.Place);

                this.AddLoss(state, node, true, first.Error.Message, first.Error);
                return null;
            }

            if (candidates.Count == 1 && this.IsKeyDamaged(state, page, candidates[0], first))
            {
                _report.Add(state.Collection, node.Position.PageID, PageType.Index, $"The key of {LossV7.Describe(node, true)} is damaged: its document has _id {ReportV7.Shorten(first.Id)}");

                return this.Return(state, node, true, candidates[0], this.ReadContent(state, candidates[0], null));
            }

            this.AddLoss(state, node, true, $"the entry leads to the document with _id {ReportV7.Shorten(first.Id)}");
            return null;
        }

        /// <summary>
        /// The key and the _id differ. If nothing else can own the document, the key is damaged and not the link.
        /// </summary>
        private bool IsKeyDamaged(State state, PageV7 page, DataBlockV7 block, ContentV7 content)
        {
            if (page.IsMisnamed || content.Bytes.IsDoubtful) return false;
            if (_indexes.IsContested(block.Position) || state.Returned.Contains(block.Place)) return false;

            // a wrong link in the block itself leads to a document whose own block can be unreadable
            if (_data.IsShared(block, true)) return false;

            var owner = _indexes.GetOwner(state.Collection, page.PageID, true);

            return owner == DataOwnerV7.Same || (owner == DataOwnerV7.Likely && _indexes.IsIntact);
        }

        /// <summary>
        /// Find a document in the right page if its index is damaged, in the entry or in the data block
        /// </summary>
        private DataBlockV7 FindByKey(State state, PageV7 page, BsonValue key)
        {
            if (key == null || page.IsMisnamed) return null;

            var owner = _indexes.GetOwner(state.Collection, page.PageID, true);

            if (owner != DataOwnerV7.Same && owner != DataOwnerV7.Likely) return null;

            // no intact page needs more searches than it has documents
            _searches.TryGetValue(page.PageID, out var count);

            if (count >= page.Blocks.Count) return null;

            _searches[page.PageID] = count + 1;

            foreach (var block in page.Blocks.Where(x => _accounted.Contains(x.Place) == false))
            {
                var content = _contents.GetKnown(block) ?? this.ReadContent(state, block, key);

                _contents.Remember(block, content);

                if (ContentReaderV7.IsSameKey(key, content.Id) && this.HasOwnEntry(state, page, block, key) == false) return block;
            }

            return null;
        }

        /// <summary>
        /// Another entry has the same key and leads to this block. Then the key of the entry that searches is damaged,
        /// and equal to the _id of another document only by chance.
        /// </summary>
        private bool HasOwnEntry(State state, PageV7 page, DataBlockV7 block, BsonValue key)
        {
            // two blocks with the same index: the entry can mean the other one
            if (_indexes.IsReferenced(block.Position) == false || page.FindBlocks(block.Position.Index).Count > 1) return false;

            if (state.Entries.TryGetValue(page.PageID, out var entries) == false)
            {
                entries = this.ReadNodes(_indexes.GetPrimaryPages(state.Collection)).Where(x => x.DataBlock.PageID == page.PageID).ToList();
                state.Entries[page.PageID] = entries;
            }

            return entries.Any(x => x.DataBlock.Equals(block.Position) && ContentReaderV7.IsSameKey(key, x.ReadKey()));
        }

        private BsonDocument ReturnConfirmed(State state, IndexNodeV7 node, DataBlockV7 block, ContentV7 content)
        {
            // another collection can have a document with the same _id
            if (_indexes.GetOwner(state.Collection, block.Position.PageID, false) == DataOwnerV7.Other)
            {
                _contents.Remember(block, content);
                this.AddLoss(state, node, true, "the entry leads to a document of another collection");
                return null;
            }

            return this.Return(state, node, true, block, content);
        }

        /// <summary>
        /// Read the document of an entry of another index, if no entry of an _id index led to it. Its key is not the
        /// _id, so nothing about the document may be doubtful.
        /// </summary>
        private BsonDocument ReadSecondary(State state, IndexNodeV7 node, Dictionary<BsonValue, LossV7> missing)
        {
            var address = node.DataBlock;

            if (state.LostAddresses.Contains(address)) return null;

            var page = this.ReadDataPage(state, node, false);

            if (page == null) return null;

            var candidates = page.FindBlocks(address.Index);

            if (candidates.Count > 0 && candidates.All(x => _accounted.Contains(x.Place))) return null;

            if (candidates.Count == 0)
            {
                this.AddLoss(state, node, false, "there is no such data block", isPageLoss: true);
                return null;
            }

            var block = candidates[0];
            var owner = _indexes.GetOwner(state.Collection, page.PageID, true);

            if (candidates.Count > 1 || page.IsMisnamed || (owner != DataOwnerV7.Same && owner != DataOwnerV7.Likely) || _data.IsShared(block, false))
            {
                this.AddLoss(state, node, false, "damage makes it uncertain that the document belongs to the entry");
                return null;
            }

            var content = this.ReadContent(state, block, null);

            if (content.Error == null && content.Bytes.IsDoubtful)
            {
                content.Error = PageV7.Damaged(string.Join(", ", content.Bytes.Warnings));
            }

            if (content.Error != null)
            {
                _accounted.Add(block.Place);
                _contents.Remember(block, content);
                this.AddLoss(state, node, false, content.Error.Message, content.Error);
                return null;
            }

            if (content.Id != null && missing.TryGetValue(content.Id, out var loss) && ContentReaderV7.IsSameKey(loss.Node.ReadKey(), content.Id))
            {
                missing.Remove(content.Id);
                loss.IsFound = true;

                _report.Add(state.Collection, loss.Node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(loss.Node, true)} was read through another index, because it was not found at {loss.Node.DataBlock}: {loss.Reason}");
            }

            return this.Return(state, node, false, block, content);
        }

        private BsonDocument Return(State state, IndexNodeV7 node, bool primary, DataBlockV7 block, ContentV7 content)
        {
            _accounted.Add(block.Place);

            if (content.Bytes.Data == null)
            {
                // nothing is damaged: the user can shorten the document in v4, but not after an upgrade without it
                throw new LiteException(0, $"The document of {LossV7.Describe(node, primary)} in collection `{ReportV7.Shorten(state.Collection)}` has {content.Bytes.Length} bytes, and the limit of this version is {MAX_DOCUMENT_SIZE} bytes. Make it smaller or delete it with LiteDB v4, then upgrade again.");
            }

            var doc = content.Document;

            // change _id PK in _chunks collection
            if (state.Collection == "_chunks")
            {
                if (ContentReaderV7.TryConvertChunkId(content.Id, out var chunkId) == false)
                {
                    this.AddLoss(state, node, primary, "its _id is not the id of a file chunk", PageV7.Damaged("invalid _id"));
                    return null;
                }

                doc["_id"] = chunkId;
            }

            foreach (var warning in content.Bytes.Warnings)
            {
                _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} (_id {ReportV7.Shorten(content.Id)}) was read, but {warning}");
            }

            if (block.IsExtended)
            {
                state.Chains.Add(block.ExtendPageID);

                if (_chains.TryGetValue(block.ExtendPageID, out var other))
                {
                    _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The documents at {other} and {block.Position} (_id {ReportV7.Shorten(content.Id)}) have the same extend page {block.ExtendPageID}, so one of them has the content of the other");
                }
                else
                {
                    _chains[block.ExtendPageID] = block.Position;
                }
            }

            state.Returned.Add(block.Place);
            state.Count++;

            // other entries can ask for it again
            if (block.IsExtended || _indexes.IsContested(block.Position)) _contents.Remember(block, content);

            return doc;
        }

        private PageV7 ReadDataPage(State state, IndexNodeV7 node, bool primary)
        {
            var page = _reader.ReadPage(node.DataBlock.PageID, PageV7.TYPE_DATA, out var error);

            if (page == null)
            {
                this.AddLoss(state, node, primary, error, isPageLoss: true);
            }
            else
            {
                this.ReportDamagedPage(state.Collection, page);
            }

            return page;
        }

        private ContentV7 ReadContent(State state, DataBlockV7 block, BsonValue wanted)
        {
            var known = _contents.GetKnown(block, wanted);

            if (known != null) return known;

            if (block.IsExtended && state.Chains.Contains(block.ExtendPageID))
            {
                return new ContentV7 { Error = PageV7.Damaged($"its extend page {block.ExtendPageID} belongs to the document at {_chains[block.ExtendPageID]}"), IsTaken = true };
            }

            return _contents.Read(block, wanted);
        }

        private void AddLoss(State state, IndexNodeV7 node, bool primary, string reason, Exception error = null, bool isPageLoss = false)
        {
            // several entries of the other indexes can name the same document
            if (state.LostAddresses.Add(node.DataBlock) == false && primary == false) return;

            state.Losses.Add(new LossV7 { Node = node, Primary = primary, Reason = reason, Error = error, IsPageLoss = isPageLoss });
        }

        /// <summary>
        /// Report each document in the file that was neither returned nor reported. Its collection is unknown,
        /// because v7 data pages do not name it.
        /// </summary>
        public void ReportUnreachable()
        {
            // the end of the database is a number in the header, and can be damaged as well
            var end = _reader.IsInterrupted ? _reader.UsedPages : _reader.FilePages;
            var last = 0u;

            // v4 reserves page 1 for its file locks and never writes a page there
            for (uint pageID = 2; pageID < end; pageID++)
            {
                var page = _reader.ReadPage(pageID, out _);

                if (page.PageType == 0) continue;

                if (pageID >= _reader.UsedPages)
                {
                    // the rest of the file can hold old copies of pages, which name another place
                    if (page.IsMisnamed || page.PageType > PageV7.TYPE_EXTEND) continue;

                    last = pageID;
                }

                // tells about a wrong page id
                _reader.ReadPage(pageID, page.PageType, out _);

                if (page.PageType == PageV7.TYPE_HEADER || page.PageType > PageV7.TYPE_EXTEND)
                {
                    _report.Add(null, pageID, PageType.Empty, $"Page {pageID} cannot be read: it has the unknown type {page.PageType}");
                }

                if (page.PageType == PageV7.TYPE_DATA) this.ReportUnreachable(page);
            }

            if (last > 0)
            {
                _report.Add(null, 0, PageType.Header, $"The header names {_reader.Header.LastPageID} as the last page, but the pages up to {last} are in use. This can also be the rest of an interrupted write");
            }
        }

        private void ReportUnreachable(PageV7 page)
        {
            this.ReportDamagedPage(null, page);

            foreach (var part in LossV7.Split(page.Blocks.Where(x => _accounted.Add(x.Place))))
            {
                var names = part.Select(x =>
                {
                    var id = (_contents.GetKnown(x, null) ?? _contents.Read(x, null)).Id;

                    return x.Position + (id == null ? " (unreadable)" : $" (_id {ReportV7.Shorten(id)})");
                });

                _report.Add(null, page.PageID, PageType.Data, $"{part.Count} document(s) on page {page.PageID} were not copied, because no readable index leads to them, so their collection is unknown: {string.Join(", ", names)}");
            }
        }

        private void ReportDamagedPage(string collection, PageV7 page)
        {
            if (page.Damage == null || _damagedPages.Add(page.PageID) == false) return;

            _report.Add(collection, page.PageID, PageType.Data, $"Data page {page.PageID} is damaged behind document {page.Blocks.Count} of {page.ItemCount}: {page.Damage}");
        }
    }
}
