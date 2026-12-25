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
            public RecoveryV7 Recovery;

            // ids of returned documents that have no _id index entry with this key
            public HashSet<BsonValue> ExtraIds = new HashSet<BsonValue>();

            // documents that only their own index entry confirms, although parts of other indexes are lost
            public int Unproven;
            public string FirstUnproven;

            public bool IsChunks => this.Collection == "_chunks";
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

        // extend pages that are known to belong to several documents
        private readonly HashSet<uint> _sharedChains = new HashSet<uint>();

        // blocks that lead to the extend pages of a document with another _id
        private readonly HashSet<AddressV7> _mismatched = new HashSet<AddressV7>();

        // a collection is lost, or has fewer documents than v4 counted
        private bool _hasGaps;

        private readonly List<State> _unproven = new List<State>();

        private readonly HashSet<uint> _damagedPages = new HashSet<uint>();

        public DocumentReaderV7(PageReaderV7 reader, IndexMapV7 indexes, ReportV7 report, bool hasLostCollection)
        {
            _reader = reader;
            _indexes = indexes;
            _report = report;
            _hasGaps = hasLostCollection;
            _data = new DataReaderV7(reader);
            _contents = new ContentReaderV7(_data);
        }

        /// <summary>
        /// Get all documents of a collection: those that its _id index names, and if some are missing
        /// there, those that its other indexes still name.
        /// </summary>
        public IEnumerable<BsonDocument> Read(string collection, long documentCount)
        {
            var state = new State { Collection = collection };

            state.Recovery = new RecoveryV7(collection, _reader, _indexes, _data, _contents, () => this.ReadNodes(_indexes.GetPrimaryPages(collection)));

            foreach (var node in this.ReadNodes(_indexes.GetPrimaryPages(collection)))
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

                foreach (var block in state.Recovery.GetUnnamed())
                {
                    var doc = this.ReadWithoutEntry(state, block);

                    if (doc != null) yield return doc;
                }
            }

            LossV7.Report(state.Losses, state.Collection, _report);

            if (state.Unproven > 0) _unproven.Add(state);

            if (state.Count < documentCount)
            {
                _report.AddCount(collection, documentCount, state.Count);
                _hasGaps = true;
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
        /// Read the document of an entry of the _id index. The key of the entry tells if it is the right one.
        /// </summary>
        private BsonDocument ReadPrimary(State state, IndexNodeV7 node)
        {
            var address = node.DataBlock;
            var key = node.ReadKey();
            var page = _reader.ReadPage(address.PageID, PageV7.TYPE_DATA, out var error);

            if (state.IsChunks && !(key is null) && ContentReaderV7.TryConvertChunkId(key, out _) == false)
            {
                if (page != null) this.Account(page.FindBlocks(address.Index));

                this.AddLoss(state, node, true, "its _id is not the id of a file chunk");
                return null;
            }

            if (page == null) return this.ReadUnnamed(state, node, key, error, isPageLoss: true);

            this.ReportDamagedPage(state.Collection, page);

            var owner = _indexes.GetOwner(state.Collection, page.PageID, false);

            // another collection can have a document with the same _id
            if (owner == DataOwnerV7.Other) return this.ReadUnnamed(state, node, key, "the entry leads to a document of another collection");

            var candidates = page.FindBlocks(address.Index);
            ContentV7 first = null;

            foreach (var block in candidates)
            {
                // two entries with the same key and the same block
                if (state.Returned.Contains(block.Place) && ContentReaderV7.IsSameKey(key, _contents.GetKnown(block)?.Id)) return null;

                var content = this.ReadContent(state, block, key);

                if (ContentReaderV7.IsSameKey(key, content.Id)) return this.ReturnConfirmed(state, node, key, owner, block, content);

                _contents.Remember(block, content);
                first = first ?? content;
            }

            if (first == null) return this.ReadUnnamed(state, node, key, "there is no such data block", isPageLoss: true);

            if (first.Error != null)
            {
                foreach (var block in candidates) _accounted.Add(block.Place);

                return this.ReadUnnamed(state, node, key, first.Error.Message, first.Error);
            }

            var id = ReportV7.Shorten(first.Id);

            if (candidates[0].IsExtended) _mismatched.Add(candidates[0].Place);

            if (state.Recovery.FindUnnamed(key) == null && candidates.Count == 1 && this.IsLinkRight(state, page, candidates[0], first))
            {
                if (state.ExtraIds.Contains(first.Id) || state.Recovery.CountEntries(first.Id) > 0)
                {
                    this.Account(candidates);
                    this.AddLoss(state, node, true, $"its _id is {id}, which another document has. The document is damaged, or its index entry");
                    return null;
                }

                if (ContentReaderV7.IsEqualInV4(key, first.Id) == false)
                {
                    _report.Add(state.Collection, page.PageID, PageType.Data, $"The document of {LossV7.Describe(node, true)} has _id {id}: one of them is damaged. It was read with _id {id}");
                }

                state.ExtraIds.Add(first.Id);

                return this.Return(state, node, true, candidates[0], this.ReadContent(state, candidates[0], null));
            }

            return this.ReadUnnamed(state, node, key, $"the entry leads to the document with _id {id}");
        }

        /// <summary>
        /// The key and the _id differ. If nothing else can own the document, the link is right, and one of the two ids is
        /// damaged.
        /// </summary>
        private bool IsLinkRight(State state, PageV7 page, DataBlockV7 block, ContentV7 content)
        {
            if (page.IsMisnamed || content.Bytes.IsDoubtful) return false;
            if (_indexes.IsContested(block.Position) || state.Returned.Contains(block.Place)) return false;

            // a wrong link in the block itself leads to a document whose own block can be unreadable
            if (_data.IsShared(block, true)) return false;

            var owner = _indexes.GetOwner(state.Collection, page.PageID, true);

            return owner == DataOwnerV7.Same || (owner == DataOwnerV7.Likely && _indexes.IsIntact);
        }

        /// <summary>
        /// The entry does not lead to its document. Search it on the pages of the collection.
        /// </summary>
        private BsonDocument ReadUnnamed(State state, IndexNodeV7 node, BsonValue key, string reason, Exception error = null, bool isPageLoss = false)
        {
            var block = state.Recovery.FindUnnamed(key);

            if (block != null && _accounted.Contains(block.Place) == false)
            {
                var content = this.ReadContent(state, block, key);

                if (content.Error == null)
                {
                    _report.Add(state.Collection, node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(node, true)} was read at {block.Position} (number {block.Place.Index + 1} of the page), because it was not found at {node.DataBlock}: {reason}");

                    return this.Return(state, node, true, block, content);
                }
            }

            this.AddLoss(state, node, true, reason, error, isPageLoss);
            return null;
        }

        /// <summary>
        /// The key is the _id of the document. Only a document with the same _id in another collection can still make it
        /// the wrong one, so check it if the page has no clear owner.
        /// </summary>
        private BsonDocument ReturnConfirmed(State state, IndexNodeV7 node, BsonValue key, DataOwnerV7 owner, DataBlockV7 block, ContentV7 content)
        {
            if (owner != DataOwnerV7.Same && (owner == DataOwnerV7.Likely && _indexes.IsIntact) == false)
            {
                // a second document with this _id would end the upgrade
                var isRepeated = owner == DataOwnerV7.Unknown && state.Recovery.CountEntries(key) > 1;

                if (isRepeated || state.Recovery.FindUnnamed(key) != null)
                {
                    _contents.Remember(block, content);

                    return this.ReadUnnamed(state, node, key, "that document can belong to another collection");
                }

                if (owner == DataOwnerV7.Unknown)
                {
                    _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} (_id {ReportV7.Shorten(content.Id)}) was read, but entries of several collections lead to its page. It can belong to another one");
                }
                else
                {
                    state.FirstUnproven = state.FirstUnproven ?? $"{block.Position} (_id {ReportV7.Shorten(content.Id)})";
                    state.Unproven++;
                }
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

            LossV7 loss = null;

            if (content.Id is object) missing.TryGetValue(content.Id, out loss);

            // an entry of the _id index leads to another document with this _id
            if (content.Id is object && loss == null && (state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0))
            {
                _accounted.Add(block.Place);
                this.AddLoss(state, node, false, $"its _id is {ReportV7.Shorten(content.Id)}, which another document has");
                return null;
            }

            if (content.Id is object) state.ExtraIds.Add(content.Id);

            if (loss != null)
            {
                missing.Remove(content.Id);
                loss.IsFound = true;

                _report.Add(state.Collection, loss.Node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(loss.Node, true)} was read through another index, because it was not found at {loss.Node.DataBlock}: {loss.Reason}");
            }

            return this.Return(state, node, false, block, content);
        }

        /// <summary>
        /// Read a document that no index leads to. All that is known is that its page belongs to the collection.
        /// </summary>
        private BsonDocument ReadWithoutEntry(State state, DataBlockV7 block)
        {
            if (_accounted.Contains(block.Place)) return null;

            var content = this.ReadContent(state, block, null);

            // the sweep over all pages reports a document that is left out here
            if (content.Error != null || state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0) return null;
            if (state.IsChunks && ContentReaderV7.TryConvertChunkId(content.Id, out _) == false) return null;

            state.ExtraIds.Add(content.Id);

            _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} (_id {ReportV7.Shorten(content.Id)}) was read, although no index leads to it: the other documents of its page belong to the collection");

            return this.Return(state, null, true, block, content);
        }

        private void Account(IEnumerable<DataBlockV7> blocks)
        {
            foreach (var block in blocks)
            {
                if (_indexes.IsContested(block.Position) == false) _accounted.Add(block.Place);
            }
        }

        private BsonDocument Return(State state, IndexNodeV7 node, bool primary, DataBlockV7 block, ContentV7 content)
        {
            _accounted.Add(block.Place);

            if (content.Bytes.Data == null)
            {
                // nothing is damaged: the user can shorten the document in v4, but not after an upgrade without it
                throw new LiteException(0, $"The document of {LossV7.Describe(node, primary)} in collection `{ReportV7.Shorten(state.Collection)}` has {content.Bytes.Length} bytes, and the limit of this version is {MAX_DOCUMENT_SIZE} bytes. Make it smaller or delete it with the version of LiteDB that wrote it (v3 or v4), then upgrade again.");
            }

            // two collections can explain one damaged link. More copies would only multiply the size of a hostile file.
            if (block.IsExtended && _sharedChains.Contains(block.ExtendPageID))
            {
                this.AddLoss(state, node, primary, $"its extend page {block.ExtendPageID} belongs to several other documents");
                return null;
            }

            var doc = content.Document;

            // change _id PK in _chunks collection
            if (state.IsChunks)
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
                    _sharedChains.Add(block.ExtendPageID);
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
            // a document of a lost collection with the right _id looks the same as the right one
            foreach (var state in _unproven.Where(x => _hasGaps))
            {
                _report.Add(state.Collection, 0, PageType.Data, $"{state.Unproven} document(s) of collection `{ReportV7.Shorten(state.Collection)}` were read, but only one index entry leads to their pages, and other parts of the file are lost. They can belong to another collection. The first is at {state.FirstUnproven}");
            }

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
            this.ReportSharedChains(page);

            foreach (var part in LossV7.Split(page.Blocks.Where(x => _accounted.Add(x.Place))))
            {
                var names = part.Select(x =>
                {
                    var content = _contents.GetKnown(x) ?? _contents.Read(x, null);

                    _contents.Remember(x, content);

                    var id = content.Id;

                    return x.Position + (id == null ? " (unreadable)" : $" (_id {ReportV7.Shorten(id)})");
                });

                _report.Add(null, page.PageID, PageType.Data, $"{part.Count} document(s) on page {page.PageID} were not copied, because no readable index leads to them, so their collection is unknown: {string.Join(", ", names)}");
            }
        }

        /// <summary>
        /// A returned document has the extend pages of a block that was not returned. Nothing tells which block has the
        /// damaged link, unless the _id of the document did not fit to the other block.
        /// </summary>
        private void ReportSharedChains(PageV7 page)
        {
            foreach (var block in page.Blocks.Where(x => x.IsExtended && _mismatched.Contains(x.Place) == false))
            {
                if (_chains.TryGetValue(block.ExtendPageID, out var other) == false || other.Equals(block.Position)) continue;
                if (_sharedChains.Add(block.ExtendPageID) == false) continue;

                _report.Add(null, page.PageID, PageType.Data, $"The document at {other} was read, but the document at {block.Position} has the same extend page {block.ExtendPageID}. One of them has the content of the other");
            }
        }

        private void ReportDamagedPage(string collection, PageV7 page)
        {
            if (page.Damage == null || _damagedPages.Add(page.PageID) == false) return;

            _report.Add(collection, page.PageID, PageType.Data, $"Data page {page.PageID} is damaged behind document {page.Blocks.Count} of {page.ItemCount}: {page.Damage}");
        }
    }
}
