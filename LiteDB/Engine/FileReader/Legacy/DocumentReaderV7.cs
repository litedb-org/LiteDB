using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads the documents of a v7 datafile through the entries of its indexes. Keeps account of every data block:
    /// each is returned once, or there is a report that names it.
    /// </summary>
    internal sealed partial class DocumentReaderV7
    {
        private readonly PageReaderV7 _reader;
        private readonly DataReaderV7 _data;
        private readonly ContentReaderV7 _contents;
        private readonly IndexMapV7 _indexes;
        private readonly ReportV7 _report;
        private readonly AccountV7 _account;
        private readonly IndexReaderV7 _nodes;
        private readonly LinkMatcherV7 _matcher;

        /// <summary>The last returned document that is not complete, see <see cref="ContentV7.LostField"/></summary>
        public ContentV7 LastWithLostField { get; private set; }

        public DocumentReaderV7(PageReaderV7 reader, IndexMapV7 indexes, ReportV7 report, bool hasLostCollection)
        {
            _reader = reader;
            _indexes = indexes;
            _report = report;
            _data = new DataReaderV7(reader);
            _contents = new ContentReaderV7(_data);
            _account = new AccountV7(reader, _contents, indexes, report, hasLostCollection);
            _nodes = new IndexReaderV7(reader, indexes);
            _matcher = new LinkMatcherV7(reader, _nodes, indexes, _data, _contents, _account);
        }

        /// <summary>
        /// Get all documents of a collection: those that its _id index names, and if some are missing
        /// there, those that its other indexes still name. Documents come in the order of the _id index, as v4 lists
        /// them: the upgrade keeps the first of several documents with an equal _id (see <see cref="RebuildDuplicates"/>).
        /// </summary>
        public IEnumerable<BsonDocument> Read(string collection, long documentCount)
        {
            var state = new CollectionStateV7 { Collection = collection };

            state.Recovery = new RecoveryV7(collection, _reader, _indexes, _data, _contents, () => _nodes.ReadPrimary(collection));

            foreach (var node in _nodes.ReadPrimaryInOrder(collection))
            {
                var doc = this.ReadPrimary(state, node);

                if (doc != null) yield return doc;
            }

            foreach (var doc in this.ReadMatches(state)) yield return doc;

            // v4 counts the documents of each collection. Those that come later can belong to another one, so they do not count.
            if (state.Count != documentCount || state.Losses.Count > 0 || state.HasStarts)
            {
                foreach (var doc in this.ReadMisnamed(state)) yield return doc;

                state.CollectMissing();

                foreach (var node in _nodes.ReadSecondary(collection))
                {
                    var doc = this.ReadSecondary(state, node);

                    if (doc != null) yield return doc;
                }

                foreach (var block in state.Recovery.GetUnnamed().Concat(_matcher.GetMisled(state)))
                {
                    var doc = this.ReadWithoutEntry(state, block);

                    if (doc != null) yield return doc;
                }
            }

            // those with a key are on pages of several collections
            foreach (var late in state.Late.Where(x => x.IsMatched == false).OrderBy(x => x.Key is object))
            {
                var doc = this.ReadLate(state, late);

                if (doc != null) yield return doc;
            }

            _matcher.CloseLosses(state);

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

            var candidates = page.FindBlocks(address.Index);
            ContentV7 first = null;

            foreach (var block in candidates)
            {
                var isKnown = ContentReaderV7.IsSameKey(key, _contents.GetKnown(block)?.Id);
                var isRefused = key is object && IsRefused(state, key);

                if (isKnown)
                {
                    // two entries with the same key and the same block
                    if (state.Returned.Contains(block.Place) || state.LatePlaces.Contains(block.Place)) return null;

                    // many blocks can lead to the same extend pages, so do not read them for each
                    if (owner == DataOwnerV7.Unknown && state.Recovery.CountEntries(key) > 1) return this.AddLate(state, new LateDocumentV7 { Node = node, Primary = true, Block = block, Key = key });

                    // a repeated key, see ReturnConfirmed: do not read it once for each entry
                    if (isRefused == false && _indexes.IsIntact == false && owner != DataOwnerV7.Unknown && state.Repeated.Contains(key)) return this.AddLate(state, new LateDocumentV7 { Node = node, Primary = true, Block = block });

                    // the document would be refused below, so do not decode it once for each collection that leads to it
                    if (this.IsDoubtful(owner) && state.Recovery.FindUnnamed(key) != null) return this.ReadUnnamed(state, node, key, "that document can belong to another collection");

                    // so was this one
                    if (isRefused == false && state.RefusedContents.TryGetValue(ContentReaderV7.GetContentKey(block), out var refused)) return this.Refuse(state, node, block, _contents.GetKnown(block), refused);
                }

                var content = isKnown && isRefused ? _contents.GetKnown(block) : _account.ReadContent(state, block, key);

                // key and _id are the same, so v4 has this id as well
                if (isRefused && (isKnown || ContentReaderV7.IsSameKey(key, content.Id)))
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
                foreach (var block in candidates.Where(x => _contents.GetKnown(x)?.Id is null)) _account.Blocks.Add(block.Place);

                var count = state.Losses.Count;
                var doc = this.ReadUnnamed(state, node, key, first.Error.Message, first.Error);
                if (state.Losses.Count > count) state.Losses[count].Block = candidates[0];
                return doc;
            }

            if (first.Bytes.Data == null && first.Id is null) throw LossV7.TooLarge(state.Collection, node, true, first.Bytes.Length);

            // the entry of another document can have the _id as its key, because that key was cut as well
            if (candidates.Count == 1 && ContentReaderV7.IsCutDate(key, first.Id) && _matcher.IsLinkRight(state, page, candidates[0], first, true))
            {
                state.ExtraIds.Add(first.Id);

                return this.ReturnConfirmed(state, node, key, owner, page, candidates[0], _account.ReadContent(state, candidates[0], null));
            }

            var id = ReportV7.Shorten(first.Id);
            var isExplained = ContentReaderV7.IsEqualInV4(key, first.Id);

            if (candidates[0].IsExtended) _account.Mismatched.Add(candidates[0].Place);

            if (state.Recovery.FindUnnamed(key) == null && candidates.Count == 1 && _matcher.IsLinkRight(state, page, candidates[0], first, isExplained))
            {
                // if the _id is the damaged part, it can be equal to that of another document
                if (isExplained == false || state.ExtraIds.Contains(first.Id) || state.Recovery.CountEntries(first.Id) > 0)
                {
                    var loss = new LossV7 { Node = node, Primary = true, Reason = $"the entry leads to the document with _id {id}" };

                    var late = new LateDocumentV7 { Node = node, Primary = true, Block = candidates[0], Id = first.Id, Loss = loss };

                    this.AddLate(state, late);
                    state.AddMisled(late);

                    // if no entry has this _id, the _id is damaged and the link is right
                    if (state.Recovery.CountEntries(first.Id) > 0) state.Misses.Add(loss);

                    return null;
                }

                state.ExtraIds.Add(first.Id);

                return this.Return(state, node, true, candidates[0], _account.ReadContent(state, candidates[0], null));
            }

            foreach (var block in candidates.Where(x => page.IsMisnamed == false))
            {
                if (_contents.GetKnown(block)?.Id is BsonValue other) state.AddMisled(new LateDocumentV7 { Node = node, Primary = true, Block = block, Id = other });
            }

            return this.ReadUnnamed(state, node, key, $"the entry leads to the document with _id {id}");
        }

        /// <summary>
        /// The entry does not lead to its document. Search it on the pages of the collection.
        /// </summary>
        private BsonDocument ReadUnnamed(CollectionStateV7 state, IndexNodeV7 node, BsonValue key, string reason, Exception error = null, bool isPageLoss = false)
        {
            var block = state.Recovery.FindUnnamed(key);

            if (block != null && _account.Blocks.Contains(block.Place) == false && IsRefused(state, key) == false)
            {
                var content = _account.ReadContent(state, block, key);

                if (content.Error == null)
                {
                    if (isPageLoss) state.LostAddresses.Add(node.DataBlock); // other indexes have the same wrong address
                    _report.AddFound(state.Collection, node, block, reason);
                    return this.Return(state, node, true, block, content);
                }
            }

            // if the link of the entry is wrong, another entry can lead to its document, see ReadMatches
            var target = _reader.ReadPage(node.DataBlock.PageID, PageV7.TYPE_DATA, out _)?.FindBlocks(node.DataBlock.Index);
            var isTargetRead = target?.Count == 1 && state.Returned.Contains(target[0].Place);
            var doc = isTargetRead ? null : this.ReadLostStart(state, node, key);

            if (doc != null) return doc;

            state.AddLoss(node, true, reason, error, isPageLoss);

            var loss = state.Losses[state.Losses.Count - 1];

            loss.IsTargetRead = isTargetRead;
            state.Misses.Add(loss);

            return null;
        }

        /// <summary>
        /// The link of an entry or of its data block is wrong. Search the document among those that no data block leads to.
        /// </summary>
        private BsonDocument ReadLostStart(CollectionStateV7 state, IndexNodeV7 node, BsonValue key)
        {
            // it would be refused
            if (key is null || IsRefused(state, key)) return null;

            var blocks = _reader.ReadPage(node.DataBlock.PageID, PageV7.TYPE_DATA, out _)?.FindBlocks(node.DataBlock.Index);
            var isFree = blocks?.Count == 1 && state.Recovery.CountEntries(key) == 1;
            var found = isFree ? _contents.FindLostStart(blocks[0], key) : null;

            // the block itself leads to another document, which its own entry can still ask for
            if (found != null && (state.Returned.Contains(blocks[0].Place) || _contents.ReadOnce(blocks[0]).Id is object)) found.Place = new AddressV7(found.ExtendPageID, ushort.MaxValue);

            if (found != null && _account.SharedChains.Contains(found.ExtendPageID) == false && _account.AddStart(found, blocks[0]))
            {
                _report.Add(state.Collection, node.DataBlock.PageID, PageType.Data, $"The document of {LossV7.Describe(node, true)} was read from extend page {found.ExtendPageID}, because its link to data block {node.DataBlock} or the link of that block to page {blocks[0].ExtendPageID} is wrong. If more links are damaged, it can be a document of another collection");

                state.HasStarts = true;

                return this.Return(state, node, true, found, _account.ReadContent(state, found, key));
            }

            return null;
        }

        /// <summary>
        /// Every chunk has the id of its file, so another document in that collection is not copied
        /// </summary>
        private static bool IsRefused(CollectionStateV7 state, BsonValue id) => state.IsChunks && ContentReaderV7.TryConvertChunkId(id, out _) == false;

        private bool IsDoubtful(DataOwnerV7 owner) => owner != DataOwnerV7.Same && (owner == DataOwnerV7.Likely && _indexes.IsIntact) == false;

        /// <summary>
        /// The key is the _id of the document. Only a document with the same _id in another collection can still make it
        /// the wrong one, so check it if the page has no clear owner.
        /// </summary>
        private BsonDocument ReturnConfirmed(CollectionStateV7 state, IndexNodeV7 node, BsonValue key, DataOwnerV7 owner, PageV7 page, DataBlockV7 block, ContentV7 content)
        {
            // Entries of another index can have been written over a part of this one. In a healthy file, two documents with one _id
            // are no damage of the index.
            if (_indexes.IsIntact == false && owner != DataOwnerV7.Unknown && state.Recovery.CountEntries(key) > 1 && state.Repeated.Add(key) == false)
            {
                _contents.Remember(block, content);
                return this.AddLate(state, new LateDocumentV7 { Node = node, Primary = true, Block = block });
            }

            if (owner != DataOwnerV7.Same && _indexes.IsForeignEntry(node, key))
            {
                return this.Refuse(state, node, block, content, "nothing links to this entry, and another one that has right links leads to the same document");
            }

            // the documents of a healthy file have their own pages, so this costs nothing there
            if (owner == DataOwnerV7.Likely || page.IsMisnamed) state.AddUnproven(block, content);

            if (this.IsDoubtful(owner))
            {
                if (owner == DataOwnerV7.Unknown && state.Recovery.CountEntries(key) > 1)
                {
                    // many entries can lead to it
                    _contents.Remember(block, content);
                    return this.AddLate(state, new LateDocumentV7 { Node = node, Primary = true, Block = block, Key = key });
                }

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
        private BsonDocument ReadSecondary(CollectionStateV7 state, IndexNodeV7 node)
        {
            var address = node.DataBlock;

            if (state.LostAddresses.Contains(address)) return null;

            var page = _reader.ReadPage(address.PageID, PageV7.TYPE_DATA, out var error);

            if (page != null) _account.ReportDamagedPage(state.Collection, page);

            var candidates = page?.FindBlocks(address.Index);

            if (candidates?.Any(x => state.Returned.Contains(x.Place)) == true) return null;

            if (candidates == null || candidates.Count == 0)
            {
                state.AddLoss(node, false, error ?? "there is no such data block", isPageLoss: true);
                return null;
            }

            if (candidates.All(x => _account.Blocks.Contains(x.Place))) return null;

            var block = candidates[0];
            var owner = _indexes.GetOwner(state.Collection, page.PageID, true);

            if (candidates.Count > 1 || page.IsMisnamed || (owner != DataOwnerV7.Same && owner != DataOwnerV7.Likely) || _data.IsShared(block, false))
            {
                state.AddLoss(node, false, "damage makes it uncertain that the document belongs to the entry");
                return null;
            }

            var content = _account.ReadContent(state, block, null);

            if (content.Error == null && content.Bytes.IsDoubtful)
            {
                content.Error = PageV7.Damaged(string.Join(", ", content.Bytes.Warnings));
            }

            if (content.Error != null)
            {
                _account.Blocks.Add(block.Place);
                _contents.Remember(block, content);
                state.AddLoss(node, false, content.Error.Message, content.Error);
                return null;
            }

            var loss = state.TakeLoss(content.Id);

            // an entry of the _id index leads to another document with this _id
            if (content.Id is object && loss == null && (state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0))
                return this.AddLate(state, new LateDocumentV7 { Node = node, Block = block });

            if (content.Id is object) state.ExtraIds.Add(content.Id);

            if (loss != null)
            {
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

            var content = _account.ReadContent(state, block, null);

            // the sweep over all pages reports a document that is left out here, also if it is too large: no version of
            // LiteDB could make it smaller without an index entry
            if (content.Error != null || content.Bytes.Data == null) return null;
            if (state.IsChunks && ContentReaderV7.TryConvertChunkId(content.Id, out _) == false) return null;

            var loss = state.TakeLoss(content.Id);

            if (loss != null)
            {
                _report.AddFound(state.Collection, loss.Node, block, loss.Reason);

                return this.Return(state, loss.Node, true, block, content);
            }

            if (state.ExtraIds.Contains(content.Id) || state.Recovery.CountEntries(content.Id) > 0)
                return this.AddLate(state, new LateDocumentV7 { Block = block });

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
            state.AddLoss(node, true, reason);
            return null;
        }

        private BsonDocument Return(CollectionStateV7 state, IndexNodeV7 node, bool primary, DataBlockV7 block, ContentV7 content)
        {
            _account.Blocks.Add(block.Place);

            if (content.Bytes.Data == null) throw LossV7.TooLarge(state.Collection, node, primary, content.Bytes.Length);

            // two collections can explain one damaged link. More copies would only multiply the size of a hostile file.
            if (block.IsExtended && _account.SharedChains.Contains(block.ExtendPageID))
            {
                var reason = $"its extend page {block.ExtendPageID} belongs to several other documents";

                if (node != null) state.AddLoss(node, primary, reason);
                else _report.Add(state.Collection, block.Position.PageID, PageType.Data, $"The document at {block.Position} was not copied: {reason}");

                return null;
            }

            var doc = content.Document;

            // change _id PK in _chunks collection
            if (state.IsChunks)
            {
                if (ContentReaderV7.TryConvertChunkId(content.Id, out var chunkId) == false)
                {
                    state.AddLoss(node, primary, "its _id is not the id of a file chunk", PageV7.Damaged("invalid _id"));
                    return null;
                }

                doc["_id"] = chunkId;
            }

            _report.AddWarnings(state.Collection, block, content);

            if (block.IsExtended)
            {
                state.Chains.Add(block.ExtendPageID);
                _account.AddChain(state.Collection, block, content.Id);
            }

            if (content.LostField != null) state.AddLostField(block, this.LastWithLostField = content);

            if (node?.DamagedLink != null) state.ReportLink(_report, node, block, primary);

            state.Returned.Add(block.Place);
            state.Count++;

            // other entries can ask for it again
            if (block.IsExtended || _indexes.IsContested(block.Position)) _contents.Remember(block, content);

            return doc;
        }
    }
}
