using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// The documents that come after those with a right index entry
    /// </summary>
    internal sealed partial class DocumentReaderV7
    {
        /// <summary>
        /// Read the documents of entries with a wrong link that other entries lead to, in the order of the index
        /// </summary>
        private IEnumerable<BsonDocument> ReadMatches(CollectionStateV7 state)
        {
            foreach (var loss in _matcher.Match(state))
            {
                var block = loss.Match.Block;
                var content = _account.ReadContent(state, block, null);

                if (content.Error != null || (content.Id is object && IsRefused(state, content.Id)))
                {
                    loss.Match.IsMatched = false;
                    continue;
                }

                loss.IsFound = true;
                _report.AddFound(state.Collection, loss.Node, block, loss.Reason);

                var doc = this.Return(state, loss.Node, true, block, content);

                if (doc != null) yield return doc;
            }

            // no other entry leads to their document, so search it among those that no data block leads to
            foreach (var loss in state.Misses.Where(x => x.IsTargetRead && x.IsFound == false && x.Match == null))
            {
                var doc = this.ReadLostStart(state, loss.Node, loss.Node.ReadKey());

                if (doc == null) continue;

                loss.IsFound = true;
                yield return doc;
            }

            // the document of these entries was not found, and the one they lead to belongs to another entry
            state.Losses.AddRange(state.Late.Where(x => x.IsMatched && x.Loss.IsFound == false).Select(x => x.Loss));
        }

        /// <summary>
        /// Read the documents of entries with a wrong link that only the entry of another document still leads to
        /// </summary>
        private IEnumerable<BsonDocument> ReadMisnamed(CollectionStateV7 state)
        {
            foreach (var item in state.Recovery.FindMisnamed(state))
            {
                var loss = item.Key;
                var block = item.Value;
                var content = _account.ReadContent(state, block, loss.Node.ReadKey());

                if (content.Error != null) continue;

                var doc = this.Return(state, loss.Node, true, block, content);

                // it has its own reason if it was refused
                loss.IsFound = true;

                if (doc == null) continue;

                _report.Add(state.Collection, loss.Node.Position.PageID, PageType.Index, $"The document of {LossV7.Describe(loss.Node, true)} was read at {block.Position}, where the entry of another document leads to, because it was not found at {loss.Node.DataBlock}: {loss.Reason}. If its _id is damaged, it can be that other document");

                yield return doc;
            }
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

        private BsonDocument AddLate(CollectionStateV7 state, LateDocumentV7 late)
        {
            // an entry of another collection must not take it for one that nobody asked for
            _account.Blocks.Add(late.Block.Place);
            state.LatePlaces.Add(late.Block.Place);

            // a large file can have many, so do not keep their bytes
            if (late.Loss == null) late.Block = new DataBlockV7 { Position = late.Block.Position, Place = late.Block.Place, ExtendPageID = late.Block.ExtendPageID };

            late.Node?.Detach();
            state.Late.Add(late);
            return null;
        }

        /// <summary>
        /// Read a document that can have the _id of another one. Then the upgrade reports it with its content.
        /// </summary>
        private BsonDocument ReadLate(CollectionStateV7 state, LateDocumentV7 late)
        {
            var node = late.Node;
            var block = late.Block;

            if (state.Returned.Contains(block.Place)) return null;

            if (late.Key is object && _account.AddCopy(block) == false)
            {
                state.AddLoss(node, late.Primary, "several other collections already have that document");
                return null;
            }

            // see AddLate. All entries of the list stay in memory until the end of the collection
            if (block.Data == null) block = _reader.ReadPage(block.Place.PageID, out _)?.Blocks.ElementAtOrDefault(block.Place.Index);

            // a document that was read since then showed that it is an extend page
            if (block == null)
            {
                var reason = $"page {late.Block.Place.PageID} is an extend page of another document";

                if (node != null) state.AddLoss(node, late.Primary, reason);
                else _report.Add(state.Collection, late.Block.Place.PageID, PageType.Data, $"The document at {late.Block.Position} was not copied: {reason}");

                return null;
            }

            var content = _account.ReadLate(state, late, block);

            if (content.Error != null)
            {
                if (node != null) state.AddLoss(node, late.Primary, content.Error.Message, content.Error);
                return null;
            }

            // the _id of a document over the size limit was not read
            if (content.Bytes.Data == null && content.Id is null) throw LossV7.TooLarge(state.Collection, node, late.Primary, content.Bytes.Length);

            if (IsRefused(state, content.Id))
            {
                if (node != null) state.AddLoss(node, late.Primary, $"its _id is {ReportV7.Shorten(content.Id)}, which is not the id of a file chunk");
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
    }
}
