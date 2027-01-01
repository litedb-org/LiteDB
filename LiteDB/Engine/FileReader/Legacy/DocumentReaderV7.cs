using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads the documents of a v7 datafile through the entries of its indexes. Keeps account of every data block:
    /// each is returned once, or there is a report that names it.
    /// </summary>
    internal sealed class DocumentReaderV7
    {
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
            _account = new AccountV7(reader, _contents, indexes, report, hasLostCollection);
        }

        /// <summary>
        /// Get all documents of a collection: those that its _id index names, and if some are missing
        /// there, those that its other indexes still name.
        /// </summary>
        public IEnumerable<BsonDocument> Read(string collection, long documentCount)
        {
            var state = new CollectionStateV7 { Collection = collection };

            state.Recovery = new RecoveryV7(collection, _reader, _indexes, _data, _contents, () => this.ReadNodes(_indexes.GetPrimaryPages(collection)));

            foreach (var node in this.ReadNodes(_indexes.GetPrimaryPages(collection)))
            {
                var doc = this.ReadPrimary(state, node);

                if (doc != null) yield return doc;
            }

            // v4 counts the documents of each collection
            if (state.Count != documentCount || state.Losses.Count > 0)
            {
                // entries of the _id index whose document can still arrive in another way
                var missing = state.Recovery.GetMissing(state);

                foreach (var item in state.Recovery.FindMisnamed(missing, state.Returned))
                {
                    var loss = missing[item.Key];
                    var content = this.ReadContent(state, item.Value, item.Key);

                    if (content.Error != null) continue;

                    missing.Remove(item.Key);
                    loss.IsFound = true;

                    var doc = this.Return(state, loss.Node, true, item.Value, content);

                    // it has its own reason if it was refused
                    if (doc == null) continue;

                    _report.Add(collection, loss.Node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(loss.Node, true)} was read at {item.Value.Position}, where the entry of another document leads to, because it was not found at {loss.Node.DataBlock}: {loss.Reason}. If its _id is damaged, it can be that other document");

                    yield return doc;
                }

                var others = this.ReadNodes(_indexes.GetSecondaryPages(collection)).Select(x => this.ReadSecondary(state, x, missing));

                // evaluated one by one: what is unnamed depends on the documents in front of it
                foreach (var doc in others.Where(x => x != null)) yield return doc;
                foreach (var doc in state.Recovery.GetUnnamed().Select(x => this.ReadWithoutEntry(state, x)).Where(x => x != null)) yield return doc;
            }

            LossV7.Report(state, _report);

            state.Report(_report);

            if (state.Unproven > 0) _account.AddUnproven(collection, state.Unproven, state.FirstUnproven);

            if (state.Count < documentCount)
            {
                _report.AddCount(collection, documentCount, state.Count);
                _account.HasGaps |= state.Count + state.Refused < documentCount;
            }
        }

        /// <summary>
        /// Report what no collection asked for. Call it after all collections were read.
        /// </summary>
        public void ReportUnreachable() => _account.ReportUnreachable();

        /// <summary>
        /// Read all index entries that have a document (the first and the last entry of an index have none)
        /// </summary>
        private IEnumerable<IndexNodeV7> ReadNodes(IEnumerable<uint> indexPages) => indexPages
            .Select(x => _reader.ReadPage(x, PageV7.TYPE_INDEX, out _))
            .Where(x => x != null) // the end of a document can prove later that this is an extend page with a damaged type
            .SelectMany(x => x.Nodes)
            .Where(x => x.HasDocument);

        /// <summary>
        /// Read the document of an entry of the _id index. The key of the entry tells if it is the right one.
        /// </summary>
        private BsonDocument ReadPrimary(CollectionStateV7 state, IndexNodeV7 node)
        {
            var address = node.DataBlock;
            var key = node.ReadKey();
            var page = _reader.ReadPage(address.PageID, PageV7.TYPE_DATA, out var error);

            if (page == null) return this.ReadUnnamed(state, node, key, error, isPageLoss: true);

            _account.ReportDamagedPage(state.Collection, page);

            var owner = _indexes.GetOwner(state.Collection, page.PageID, false);

            // another collection can have a document with the same _id
            if (owner == DataOwnerV7.Other) return this.ReadUnnamed(state, node, key, "the entry leads to a document of another collection");

            // Entries of several collections lead to the page, and two of this one have the same key. Refuse them before
            // the document is read: there can be many.
            if (owner == DataOwnerV7.Unknown && key is object && state.Recovery.CountEntries(key) > 1)
            {
                return this.ReadUnnamed(state, node, key, "that document can belong to another collection, and another entry has the same key");
            }

            var candidates = page.FindBlocks(address.Index);
            ContentV7 first = null;

            foreach (var block in candidates)
            {
                // two entries with the same key and the same block
                if (state.Returned.Contains(block.Place) && ContentReaderV7.IsSameKey(key, _contents.GetKnown(block)?.Id)) return null;

                // the document would be refused below, so do not decode it once for each collection that leads to it
                if (this.IsDoubtful(owner) && ContentReaderV7.IsSameKey(key, _contents.GetKnown(block)?.Id) && state.Recovery.FindUnnamed(key) != null)
                {
                    return this.ReadUnnamed(state, node, key, "that document can belong to another collection");
                }

                // so was this one
                if (state.RefusedContents.TryGetValue(ContentReaderV7.GetContentKey(block), out var refused) && ContentReaderV7.IsSameKey(key, _contents.GetKnown(block)?.Id))
                {
                    return this.Refuse(state, node, block, _contents.GetKnown(block), refused);
                }

                var content = this.ReadContent(state, block, key);

                // key and _id are the same, so v4 has this id as well
                if (state.IsChunks && ContentReaderV7.IsSameKey(key, content.Id) && ContentReaderV7.TryConvertChunkId(key, out _) == false)
                {
                    state.Refused++;
                    return this.Refuse(state, node, block, content, "its _id is not the id of a file chunk");
                }

                if (ContentReaderV7.IsSameKey(key, content.Id)) return this.ReturnConfirmed(state, node, key, owner, page, block, content);

                _contents.Remember(block, content);
                first = first ?? content;
            }

            if (first == null) return this.ReadUnnamed(state, node, key, "there is no such data block", isPageLoss: true);

            if (first.Error != null)
            {
                foreach (var block in candidates) _account.Blocks.Add(block.Place);

                return this.ReadUnnamed(state, node, key, first.Error.Message, first.Error);
            }

            if (first.Bytes.Data == null && first.Id is null) throw LossV7.TooLarge(state.Collection, node, true, first.Bytes.Length);

            // the entry of another document can have the _id as its key, because that key was cut as well
            if (candidates.Count == 1 && ContentReaderV7.IsCutDate(key, first.Id) && this.IsLinkRight(state, page, candidates[0], first, true))
            {
                state.ExtraIds.Add(first.Id);

                return this.ReturnConfirmed(state, node, key, owner, page, candidates[0], this.ReadContent(state, candidates[0], null));
            }

            var id = ReportV7.Shorten(first.Id);
            var isExplained = ContentReaderV7.IsEqualInV4(key, first.Id);

            if (candidates[0].IsExtended) _account.Mismatched.Add(candidates[0].Place);

            if (state.Recovery.FindUnnamed(key) == null && candidates.Count == 1 && this.IsLinkRight(state, page, candidates[0], first, isExplained))
            {
                // v4 can write a document over another one whose key it calls equal. Without damage, the user must decide.
                var isMadeByV4 = isExplained && _indexes.IsIntact;

                if (isMadeByV4 == false && (state.ExtraIds.Contains(first.Id) || state.Recovery.CountEntries(first.Id) > 0))
                {
                    this.AccountFor(candidates);
                    this.AddLoss(state, node, true, $"its _id is {id}, which another document has. The document is damaged, or its index entry");
                    return null;
                }

                if (isExplained == false)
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
        /// <param name="isExplained">The difference is one that v4 makes, so damage of other parts of the file is no doubt</param>
        private bool IsLinkRight(CollectionStateV7 state, PageV7 page, DataBlockV7 block, ContentV7 content, bool isExplained)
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
        /// The entry does not lead to its document. Search it on the pages of the collection.
        /// </summary>
        private BsonDocument ReadUnnamed(CollectionStateV7 state, IndexNodeV7 node, BsonValue key, string reason, Exception error = null, bool isPageLoss = false)
        {
            var block = state.Recovery.FindUnnamed(key);

            if (block != null && _account.Blocks.Contains(block.Place) == false)
            {
                var content = this.ReadContent(state, block, key);

                if (content.Error == null)
                {
                    _report.Add(state.Collection, node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(node, true)} was read at {block.Position} (number {block.Place.Index + 1} of the page), because it was not found at {node.DataBlock}: {reason}");

                    return this.Return(state, node, true, block, content);
                }
            }

            var blocks = _reader.ReadPage(node.DataBlock.PageID, PageV7.TYPE_DATA, out _)?.FindBlocks(node.DataBlock.Index);
            var isFree = key is object && blocks?.Count == 1 && state.Returned.Contains(blocks[0].Place) == false && state.ExtraIds.Contains(key) == false && state.Recovery.CountEntries(key) == 1;
            var found = isFree ? _contents.FindLostStart(blocks[0], key) : null;

            if (found != null && _account.AddStart(found))
            {
                _report.Add(state.Collection, node.DataBlock.PageID, PageType.Data, $"The document of {LossV7.Describe(node, true)} was read from extend page {found.ExtendPageID}, because its data block {node.DataBlock} has a wrong link to page {blocks[0].ExtendPageID}. If more links are damaged, it can be a document of another collection");

                return this.Return(state, node, true, found, this.ReadContent(state, found, key));
            }

            this.AddLoss(state, node, true, reason, error, isPageLoss);
            return null;
        }

        private bool IsDoubtful(DataOwnerV7 owner) => owner != DataOwnerV7.Same && (owner == DataOwnerV7.Likely && _indexes.IsIntact) == false;

        /// <summary>
        /// The key is the _id of the document. Only a document with the same _id in another collection can still make it
        /// the wrong one, so check it if the page has no clear owner.
        /// </summary>
        private BsonDocument ReturnConfirmed(CollectionStateV7 state, IndexNodeV7 node, BsonValue key, DataOwnerV7 owner, PageV7 page, DataBlockV7 block, ContentV7 content)
        {
            // Entries of another index can have been written over a part of this one. In a healthy file, two documents with one _id
            // are no damage of the index, and the user must decide.
            if (_indexes.IsIntact == false && state.Recovery.CountEntries(key) > 1 && state.Repeated.Add(key) == false)
            {
                return this.Refuse(state, node, block, content, "a document with this _id was already read, and one of them can belong to another collection");
            }

            if (owner != DataOwnerV7.Same && _indexes.IsForeignEntry(node, key))
            {
                return this.Refuse(state, node, block, content, "nothing links to this entry, and another one that has right links leads to the same document");
            }

            // the documents of a healthy file have their own pages, so this costs nothing there
            if (owner == DataOwnerV7.Likely || page.IsMisnamed) state.AddUnproven(block, content);

            if (this.IsDoubtful(owner))
            {
                if (state.Recovery.FindUnnamed(key) != null)
                {
                    _contents.Remember(block, content);

                    return this.ReadUnnamed(state, node, key, "that document can belong to another collection");
                }

                if (owner == DataOwnerV7.Unknown)
                {
                    if (_account.AddCopy(block) == false) return this.Refuse(state, node, block, content, "several other collections already have that document");
                    _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} (_id {ReportV7.Shorten(content.Id)}) was read, but entries of several collections lead to its page. It can belong to another one");
                }
            }

            return this.Return(state, node, true, block, content);
        }

        /// <summary>
        /// Read the document of an entry of another index, if no entry of an _id index led to it. Its key is not the
        /// _id, so nothing about the document may be doubtful.
        /// </summary>
        private BsonDocument ReadSecondary(CollectionStateV7 state, IndexNodeV7 node, Dictionary<BsonValue, LossV7> missing)
        {
            var address = node.DataBlock;

            if (state.LostAddresses.Contains(address)) return null;

            var page = _reader.ReadPage(address.PageID, PageV7.TYPE_DATA, out var error);

            if (page != null) _account.ReportDamagedPage(state.Collection, page);

            var candidates = page?.FindBlocks(address.Index);

            if (candidates == null || candidates.Count == 0)
            {
                this.AddLoss(state, node, false, error ?? "there is no such data block", isPageLoss: true);
                return null;
            }

            if (candidates.All(x => _account.Blocks.Contains(x.Place))) return null;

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

            LossV7 loss = null;

            if (content.Id is object) missing.TryGetValue(content.Id, out loss);

            // an entry of the _id index leads to another document with this _id
            if (content.Id is object && loss == null && (state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0))
            {
                _account.Blocks.Add(block.Place);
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

            var doc = this.Return(state, node, false, block, content);

            if (loss == null && doc != null) state.AddUnlisted(block, content);

            return doc;
        }

        /// <summary>
        /// Read a document that no index leads to. All that is known is that its page belongs to the collection.
        /// </summary>
        private BsonDocument ReadWithoutEntry(CollectionStateV7 state, DataBlockV7 block)
        {
            if (_account.Blocks.Contains(block.Place)) return null;

            // Part of a page of another collection, or of an old page, can have been written there. No entry is lost, so one would lead to it.
            if (_indexes.IsIntact && _reader.ReadPage(block.Place.PageID, out _).IsBehindDamage(block)) return null;

            var content = this.ReadContent(state, block, null);

            // the sweep over all pages reports a document that is left out here
            if (content.Error != null || content.Bytes.Data == null || state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0) return null;
            if (state.IsChunks && ContentReaderV7.TryConvertChunkId(content.Id, out _) == false) return null;

            state.ExtraIds.Add(content.Id);

            _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} (_id {ReportV7.Shorten(content.Id)}) was read, although no index leads to it: the other documents of its page belong to the collection");

            return this.Return(state, null, true, block, content);
        }

        /// <summary>
        /// Do not return a document that was read. Keep the reason, so that the next entry does not read it again.
        /// </summary>
        private BsonDocument Refuse(CollectionStateV7 state, IndexNodeV7 node, DataBlockV7 block, ContentV7 content, string reason)
        {
            _account.Blocks.Add(block.Place);
            _contents.Remember(block, content);
            state.RefusedContents[ContentReaderV7.GetContentKey(block)] = reason;
            this.AddLoss(state, node, true, reason);
            return null;
        }

        private void AccountFor(IEnumerable<DataBlockV7> blocks)
        {
            foreach (var block in blocks)
            {
                if (_indexes.IsContested(block.Position) == false) _account.Blocks.Add(block.Place);
            }
        }

        private BsonDocument Return(CollectionStateV7 state, IndexNodeV7 node, bool primary, DataBlockV7 block, ContentV7 content)
        {
            _account.Blocks.Add(block.Place);

            if (content.Bytes.Data == null)
            {
                throw LossV7.TooLarge(state.Collection, node, primary, content.Bytes.Length);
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
                _account.AddChain(state.Collection, block, content.Id);
            }

            if (content.LostField != null) state.AddLostField(block, content);

            if (node?.DamagedLink != null) state.ReportLink(_report, node, block, primary);

            state.Returned.Add(block.Place);
            state.Count++;

            // other entries can ask for it again
            if (block.IsExtended || _indexes.IsContested(block.Position)) _contents.Remember(block, content);

            return doc;
        }

        private ContentV7 ReadContent(CollectionStateV7 state, DataBlockV7 block, BsonValue wanted)
        {
            var known = _contents.GetKnown(block, wanted);

            return known ?? _account.FindTaken(state, block) ?? _contents.Read(block, wanted);
        }

        private void AddLoss(CollectionStateV7 state, IndexNodeV7 node, bool primary, string reason, Exception error = null, bool isPageLoss = false)
        {
            // several entries of the other indexes can name the same document
            if (state.LostAddresses.Add(node.DataBlock) == false && primary == false) return;

            state.Losses.Add(new LossV7 { Node = node, Primary = primary, Reason = reason, Error = error, IsPageLoss = isPageLoss });
        }
    }
}
