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

            // _id => block that an entry with another key leads to
            public Dictionary<BsonValue, DataBlockV7> Misled = new Dictionary<BsonValue, DataBlockV7>();

            // documents whose _id is damaged, or that another one has as well. They come last, so that the upgrade keeps
            // the other one.
            public List<LateDocumentV7> Late = new List<LateDocumentV7>();

            // entries of the _id index that do not lead to their document, in the order of the index
            public List<LossV7> Misses = new List<LossV7>();

            // those of them whose document can still arrive through other indexes or without one, by their key
            public Dictionary<BsonValue, Queue<LossV7>> Missing = new Dictionary<BsonValue, Queue<LossV7>>();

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
        private readonly AccountV7 _account;

        public DocumentReaderV7(PageReaderV7 reader, IndexMapV7 indexes, ReportV7 report, bool hasLostCollection)
        {
            _reader = reader;
            _indexes = indexes;
            _report = report;
            _data = new DataReaderV7(reader);
            _contents = new ContentReaderV7(_data);
            _account = new AccountV7(reader, _contents, report) { HasGaps = hasLostCollection };
        }

        /// <summary>
        /// Get all documents of a collection: those that its _id index names, and if some are missing
        /// there, those that its other indexes still name. Documents come in the order of the _id index, as v4 lists
        /// them: the upgrade keeps the first of several documents with an equal _id (see <see cref="RebuildDuplicates"/>).
        /// </summary>
        public IEnumerable<BsonDocument> Read(string collection, long documentCount)
        {
            var state = new State { Collection = collection };

            state.Recovery = new RecoveryV7(collection, _reader, _indexes, _data, _contents, () => this.ReadNodes(_indexes.GetPrimaryPages(collection)));

            foreach (var node in this.ReadNodesInOrder(_indexes.GetPrimaryPages(collection), _indexes.GetPrimaryHead(collection)))
            {
                var doc = this.ReadPrimary(state, node);

                if (doc != null) yield return doc;
            }

            foreach (var doc in this.ReadMatches(state)) yield return doc;

            // v4 counts the documents of each collection
            if (state.Count + state.Late.Count(x => x.IsMatched == false) != documentCount || state.Losses.Count > 0)
            {
                foreach (var loss in state.Losses.Where(x => x.IsFound == false))
                {
                    var key = loss.Node.ReadKey();

                    if (key is null) continue;
                    if (state.Missing.TryGetValue(key, out var losses) == false) state.Missing[key] = losses = new Queue<LossV7>();

                    losses.Enqueue(loss);
                }

                foreach (var node in this.ReadNodes(_indexes.GetSecondaryPages(collection)))
                {
                    var doc = this.ReadSecondary(state, node);

                    if (doc != null) yield return doc;
                }

                foreach (var block in state.Recovery.GetUnnamed().Concat(this.GetMisled(state)))
                {
                    var doc = this.ReadWithoutEntry(state, block);

                    if (doc != null) yield return doc;
                }
            }

            foreach (var late in state.Late.Where(x => x.IsMatched == false))
            {
                var doc = this.ReadLate(state, late);

                if (doc != null) yield return doc;
            }

            LossV7.Report(state.Losses, state.Collection, _report);

            if (state.Unproven > 0) _account.AddUnproven(collection, state.Unproven, state.FirstUnproven);

            if (state.Count < documentCount)
            {
                _report.AddCount(collection, documentCount, state.Count);
                _account.HasGaps = true;
            }
        }

        /// <summary>
        /// Report what no collection asked for. Call it after all collections were read.
        /// </summary>
        public void ReportUnreachable() => _account.ReportUnreachable();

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
            var key = node.ReadKey();
            var page = _reader.ReadPage(address.PageID, PageV7.TYPE_DATA, out var error);

            if (state.IsChunks && !(key is null) && ContentReaderV7.TryConvertChunkId(key, out _) == false)
            {
                if (page != null) this.AccountFor(page.FindBlocks(address.Index));

                this.AddLoss(state, node, true, "its _id is not the id of a file chunk");
                return null;
            }

            if (page == null) return this.ReadUnnamed(state, node, key, error, isPageLoss: true);

            _account.ReportDamagedPage(state.Collection, page);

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
                foreach (var block in candidates) _account.Blocks.Add(block.Place);

                return this.ReadUnnamed(state, node, key, first.Error.Message, first.Error);
            }

            var id = ReportV7.Shorten(first.Id);

            foreach (var block in candidates.Where(x => page.IsMisnamed == false))
            {
                if (_contents.GetKnown(block)?.Id is BsonValue other) state.Misled[other] = block;
            }

            if (candidates[0].IsExtended) _account.Mismatched.Add(candidates[0].Place);

            if (state.Recovery.FindUnnamed(key) == null && candidates.Count == 1 && this.IsLinkRight(state, page, candidates[0], first))
            {
                // if the _id is the damaged part, it can be equal to that of another document
                if (ContentReaderV7.IsEqualInV4(key, first.Id) == false || state.ExtraIds.Contains(first.Id) || state.Recovery.CountEntries(first.Id) > 0)
                {
                    var loss = new LossV7 { Node = node, Primary = true, Reason = $"the entry leads to the document with _id {id}" };

                    this.AddLate(state, new LateDocumentV7 { Node = node, Primary = true, Block = candidates[0], Id = first.Id, Loss = loss });

                    // if no entry has this _id, the _id is damaged and the link is right
                    if (state.Recovery.CountEntries(first.Id) > 0) state.Misses.Add(loss);

                    return null;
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

            if (block != null && _account.Blocks.Contains(block.Place) == false)
            {
                var content = this.ReadContent(state, block, key);

                if (content.Error == null)
                {
                    this.ReportFound(state, node, block, reason);

                    return this.Return(state, node, true, block, content);
                }
            }

            this.AddLoss(state, node, true, reason, error, isPageLoss);
            state.Misses.Add(state.Losses[state.Losses.Count - 1]);
            return null;
        }

        /// <summary>
        /// Several damaged links: an entry leads to the document of another one, and that one leads to a third document or
        /// to nothing. Read each document for the entry with its _id, in the order of the index.
        /// </summary>
        private IEnumerable<BsonDocument> ReadMatches(State state)
        {
            if (state.Misses.Count == 0) yield break;

            var lates = state.Late.Where(x => x.Loss != null).ToList();
            var ofLates = new HashSet<LossV7>(lates.Select(x => x.Loss));

            LateDocumentV7.Match(state.Misses.Where(x => ofLates.Contains(x) == false && this.IsLinkWrong(x)), lates);

            foreach (var loss in state.Misses.Where(x => x.IsLinkWrong))
            {
                var late = loss.Match;
                var key = loss.Node.ReadKey();

                if (key is null) continue;

                var block = late?.Block ?? (state.Misled.TryGetValue(key, out var misled) && this.IsMisled(state, misled, true) ? misled : null);

                if (block == null || state.Returned.Contains(block.Place)) continue;

                var content = this.ReadContent(state, block, null);

                if (content.Error != null)
                {
                    if (late != null) late.IsMatched = false;
                    continue;
                }

                loss.IsFound = true;
                this.ReportFound(state, loss.Node, block, loss.Reason);

                var doc = this.Return(state, loss.Node, true, block, content);

                if (doc != null) yield return doc;
            }

            // the document of these entries was not found, and the one they lead to belongs to another entry
            state.Losses.AddRange(state.Late.Where(x => x.IsMatched && x.Loss.IsFound == false).Select(x => x.Loss));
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

            if (pageID >= Math.Max(_reader.FilePages, _reader.ExpectedPages)) return true;

            var page = _reader.ReadPage(pageID, PageV7.TYPE_DATA, out _);

            return page != null && page.Damage == null;
        }

        /// <summary>
        /// Documents that only entries of other documents lead to. Their page must certainly belong to the collection,
        /// or an entry of the collection must miss them.
        /// </summary>
        private IEnumerable<DataBlockV7> GetMisled(State state)
        {
            return state.Misled.Where(x => this.IsMisled(state, x.Value, state.Missing.ContainsKey(x.Key))).Select(x => x.Value);
        }

        private bool IsMisled(State state, DataBlockV7 block, bool isMissing)
        {
            if (_account.Blocks.Contains(block.Place)) return false;
            if (_contents.GetKnown(block)?.Bytes.IsDoubtful != false || _data.IsShared(block, true)) return false;

            var owner = _indexes.GetOwner(state.Collection, block.Position.PageID, true);

            return owner == DataOwnerV7.Same || (owner == DataOwnerV7.Likely && isMissing);
        }

        /// <summary>
        /// The key is the _id of the document. Only a document with the same _id in another collection can still make it
        /// the wrong one, so check it if the page has no clear owner.
        /// </summary>
        private BsonDocument ReturnConfirmed(State state, IndexNodeV7 node, BsonValue key, DataOwnerV7 owner, DataBlockV7 block, ContentV7 content)
        {
            if (owner != DataOwnerV7.Same && (owner == DataOwnerV7.Likely && _indexes.IsIntact) == false)
            {
                if (owner == DataOwnerV7.Unknown && state.Recovery.CountEntries(key) > 1)
                {
                    this.AddLate(state, new LateDocumentV7 { Node = node, Primary = true, Block = block, Key = key });
                    return null;
                }

                if (state.Recovery.FindUnnamed(key) != null)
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
        private BsonDocument ReadSecondary(State state, IndexNodeV7 node)
        {
            var address = node.DataBlock;

            if (state.LostAddresses.Contains(address)) return null;

            var page = this.ReadDataPage(state, node, false);

            if (page == null) return null;

            var candidates = page.FindBlocks(address.Index);

            if (candidates.Count > 0 && candidates.All(x => _account.Blocks.Contains(x.Place))) return null;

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
                _account.Blocks.Add(block.Place);
                _contents.Remember(block, content);
                this.AddLoss(state, node, false, content.Error.Message, content.Error);
                return null;
            }

            var loss = this.TakeLoss(state, content.Id);

            // an entry of the _id index leads to another document with this _id
            if (content.Id is object && loss == null && (state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0))
            {
                this.AddLate(state, new LateDocumentV7 { Node = node, Block = block });
                return null;
            }

            if (content.Id is object) state.ExtraIds.Add(content.Id);

            if (loss != null)
            {
                _report.Add(state.Collection, loss.Node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(loss.Node, true)} was read through another index, because it was not found at {loss.Node.DataBlock}: {loss.Reason}");
            }

            return this.Return(state, node, false, block, content);
        }

        /// <summary>
        /// Read a document that no index leads to. All that is known is that its page belongs to the collection.
        /// </summary>
        private BsonDocument ReadWithoutEntry(State state, DataBlockV7 block)
        {
            if (_account.Blocks.Contains(block.Place)) return null;

            var content = this.ReadContent(state, block, null);

            // the sweep over all pages reports a document that is left out here, also if it is too large: no version of
            // LiteDB could make it smaller without an index entry
            if (content.Error != null || content.Bytes.Data == null) return null;
            if (state.IsChunks && ContentReaderV7.TryConvertChunkId(content.Id, out _) == false) return null;

            var loss = this.TakeLoss(state, content.Id);

            if (loss != null)
            {
                this.ReportFound(state, loss.Node, block, loss.Reason);

                return this.Return(state, loss.Node, true, block, content);
            }

            if (state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0)
            {
                this.AddLate(state, new LateDocumentV7 { Block = block });
                return null;
            }

            state.ExtraIds.Add(content.Id);

            _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} (_id {ReportV7.Shorten(content.Id)}) was read, although no index leads to it: the other documents of its page belong to the collection");

            return this.Return(state, null, true, block, content);
        }

        /// <summary>
        /// Get an entry of the _id index with this key whose document was not found. It counts as found from now on.
        /// </summary>
        private LossV7 TakeLoss(State state, BsonValue id)
        {
            if (id is null || state.Missing.TryGetValue(id, out var losses) == false) return null;

            var loss = losses.Dequeue();

            if (losses.Count == 0) state.Missing.Remove(id);

            loss.IsFound = true;

            return loss;
        }

        private void ReportFound(State state, IndexNodeV7 node, DataBlockV7 block, string reason) =>
            _report.Add(state.Collection, node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(node, true)} was read at {block.Position} (number {block.Place.Index + 1} of the page), because it was not found at {node.DataBlock}: {reason}");

        private void AddLate(State state, LateDocumentV7 late)
        {
            // an entry of another collection must not take it for one that nobody asked for
            _account.Blocks.Add(late.Block.Place);
            state.Late.Add(late);
        }

        /// <summary>
        /// Read a document that can have the _id of another one. Then the upgrade reports it with its content.
        /// </summary>
        private BsonDocument ReadLate(State state, LateDocumentV7 late)
        {
            var node = late.Node;
            var block = late.Block;

            if (state.Returned.Contains(block.Place)) return null;

            var content = this.ReadContent(state, block, late.Key);

            if (content.Error != null)
            {
                if (node != null) this.AddLoss(state, node, late.Primary, content.Error.Message, content.Error);
                return null;
            }

            var id = ReportV7.Shorten(content.Id);

            if (state.ExtraIds.Contains(content.Id) == false && state.Recovery.CountEntries(content.Id) == 0)
            {
                state.ExtraIds.Add(content.Id);

                _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document of {LossV7.Describe(node, true)} has _id {id}: one of them is damaged. It was read with _id {id}");

                return this.Return(state, node, late.Primary, block, content);
            }

            var source = node == null ? "no index leads to it" : $"{LossV7.Describe(node, late.Primary)} leads to it";

            if (_indexes.GetOwner(state.Collection, block.Position.PageID, true) == DataOwnerV7.Unknown) source += ". Entries of several collections lead to its page, so it can belong to another one";

            _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} was read last: its _id is {id}, which another document or index entry has as well, and {source}");

            return this.Return(state, node, late.Primary, block, content);
        }

        private void AccountFor(IEnumerable<DataBlockV7> blocks)
        {
            foreach (var block in blocks)
            {
                if (_indexes.IsContested(block.Position) == false) _account.Blocks.Add(block.Place);
            }
        }

        private BsonDocument Return(State state, IndexNodeV7 node, bool primary, DataBlockV7 block, ContentV7 content)
        {
            _account.Blocks.Add(block.Place);

            if (content.Bytes.Data == null)
            {
                // nothing is damaged: the user can shorten the document in v4, but not after an upgrade without it
                throw new LiteException(0, $"The document of {LossV7.Describe(node, primary)} in collection `{ReportV7.Shorten(state.Collection)}` has {content.Bytes.Length} bytes, and the limit of this version is {MAX_DOCUMENT_SIZE} bytes. Make it smaller or delete it with the version of LiteDB that wrote it (v3 or v4), then upgrade again.");
            }

            // two collections can explain one damaged link. More copies would only multiply the size of a hostile file.
            if (block.IsExtended && _account.SharedChains.Contains(block.ExtendPageID))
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

                if (_account.Chains.TryGetValue(block.ExtendPageID, out var other))
                {
                    _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The documents at {other} and {block.Position} (_id {ReportV7.Shorten(content.Id)}) have the same extend page {block.ExtendPageID}, so one of them has the content of the other");
                    _account.SharedChains.Add(block.ExtendPageID);
                }
                else
                {
                    _account.Chains[block.ExtendPageID] = block.Position;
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
                _account.ReportDamagedPage(state.Collection, page);
            }

            return page;
        }

        private ContentV7 ReadContent(State state, DataBlockV7 block, BsonValue wanted)
        {
            var known = _contents.GetKnown(block, wanted);

            if (known != null) return known;

            if (block.IsExtended && state.Chains.Contains(block.ExtendPageID))
            {
                return new ContentV7 { Error = PageV7.Damaged($"its extend page {block.ExtendPageID} belongs to the document at {_account.Chains[block.ExtendPageID]}"), IsTaken = true };
            }

            return _contents.Read(block, wanted);
        }

        private void AddLoss(State state, IndexNodeV7 node, bool primary, string reason, Exception error = null, bool isPageLoss = false)
        {
            // several entries of the other indexes can name the same document
            if (state.LostAddresses.Add(node.DataBlock) == false && primary == false) return;

            state.Losses.Add(new LossV7 { Node = node, Primary = primary, Reason = reason, Error = error, IsPageLoss = isPageLoss });
        }
    }
}
