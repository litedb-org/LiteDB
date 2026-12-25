using System;
using System.Collections.Generic;
using System.IO;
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
        /// What is known about a data block. The document is not kept after its first use.
        /// </summary>
        private sealed class Content
        {
            public BsonDocument Document;
            public BsonValue Id;
            public DocumentBytesV7 Bytes;
            public Exception Error;
        }

        /// <summary>
        /// An index entry without its document
        /// </summary>
        private sealed class Loss
        {
            public IndexNodeV7 Node;
            public bool Primary;
            public string Reason;
            public Exception Error;

            // another index led to the document
            public bool IsFound;

            // the reason is the same for all entries that lead to the data page
            public bool IsPageLoss;
        }

        /// <summary>
        /// Progress of the collection that is being read
        /// </summary>
        private sealed class State
        {
            public string Collection;
            public BlockSetV7 Returned = new BlockSetV7();
            public HashSet<uint> Chains = new HashSet<uint>();
            public BlockSetV7 LostAddresses = new BlockSetV7();
            public List<Loss> Losses = new List<Loss>();
            public long Count;
        }

        private const int ITEMS_PER_REPORT = 100;

        private readonly PageReaderV7 _reader;
        private readonly DataReaderV7 _data;
        private readonly IndexMapV7 _indexes;
        private readonly ReportV7 _report;

        // blocks that were returned as document or reported as lost, by their place in the page
        private readonly BlockSetV7 _accounted = new BlockSetV7();

        // ids of blocks that can be asked for again, so that no document is decoded for each entry that leads to it
        private readonly Dictionary<AddressV7, Content> _known = new Dictionary<AddressV7, Content>();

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
        }

        /// <summary>
        /// Get all documents of a collection: those that its _id index names, and if some are missing
        /// there, those that its other indexes still name.
        /// </summary>
        public IEnumerable<BsonDocument> Read(string collection, long documentCount)
        {
            var state = new State { Collection = collection };

            foreach (var node in this.ReadNodes(_indexes.GetPrimaryPages(collection)))
            {
                var doc = this.ReadPrimary(state, node);

                if (doc != null) yield return doc;
            }

            // v4 counts the documents of each collection
            if (state.Count != documentCount || state.Losses.Count > 0)
            {
                // entries of the _id index whose document can still arrive through another index
                var missing = new Dictionary<BsonValue, Loss>();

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

            this.ReportLosses(state);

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
        /// Read the document of an entry of the _id index. The key of the entry tells if it is the right one.
        /// </summary>
        private BsonDocument ReadPrimary(State state, IndexNodeV7 node)
        {
            var address = node.DataBlock;
            var page = this.ReadDataPage(state, node, true);

            if (page == null) return null;

            var key = node.ReadKey();
            var candidates = page.FindBlocks(address.Index);
            Content first = null;

            foreach (var block in candidates)
            {
                // two entries with the same key and the same block
                if (state.Returned.Contains(block.Place) && IsSameKey(key, this.GetKnown(block)?.Id)) return null;

                var content = this.ReadContent(state, block, key);

                if (IsSameKey(key, content.Id)) return this.ReturnConfirmed(state, node, block, content);

                this.Remember(block, content);
                first = first ?? content;
            }

            var moved = this.FindByKey(state, page, key);

            if (moved != null)
            {
                _report.Add(state.Collection, page.PageID, PageType.Data, $"The document of {Describe(node, true)} was read at place {moved.Place.Index + 1} of page {page.PageID}, because the index of a data block is damaged");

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
                _report.Add(state.Collection, node.Position.PageID, PageType.Index, $"The key of {Describe(node, true)} is damaged: its document has _id {ReportV7.Shorten(first.Id)}");

                return this.Return(state, node, true, candidates[0], this.ReadContent(state, candidates[0], null));
            }

            this.AddLoss(state, node, true, $"the entry leads to the document with _id {ReportV7.Shorten(first.Id)}");
            return null;
        }

        /// <summary>
        /// The key and the _id differ. If nothing else can own the document, the key is damaged and not the link.
        /// </summary>
        private bool IsKeyDamaged(State state, PageV7 page, DataBlockV7 block, Content content)
        {
            if (page.IsMisnamed || content.Bytes.IsDoubtful) return false;
            if (_indexes.IsContested(block.Position) || state.Returned.Contains(block.Place)) return false;

            // a wrong link in the block itself leads to a document whose own block can be unreadable
            if (_data.IsShared(block, true)) return false;

            var owner = _indexes.GetOwner(state.Collection, page.PageID, true);

            return owner == DataOwnerV7.Same || (owner == DataOwnerV7.Likely && _indexes.IsIntact);
        }

        /// <summary>
        /// Find a document whose data block has a damaged index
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
                var content = this.GetKnown(block) ?? this.ReadContent(state, block, key);

                this.Remember(block, content);

                if (IsSameKey(key, content.Id)) return block;
            }

            return null;
        }

        private BsonDocument ReturnConfirmed(State state, IndexNodeV7 node, DataBlockV7 block, Content content)
        {
            // another collection can have a document with the same _id
            if (_indexes.GetOwner(state.Collection, block.Position.PageID, false) == DataOwnerV7.Other)
            {
                this.Remember(block, content);
                this.AddLoss(state, node, true, "the entry leads to a document of another collection");
                return null;
            }

            return this.Return(state, node, true, block, content);
        }

        /// <summary>
        /// Read the document of an entry of another index, if no entry of an _id index led to it. Its key is not the
        /// _id, so nothing about the document may be doubtful.
        /// </summary>
        private BsonDocument ReadSecondary(State state, IndexNodeV7 node, Dictionary<BsonValue, Loss> missing)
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
                this.Remember(block, content);
                this.AddLoss(state, node, false, content.Error.Message, content.Error);
                return null;
            }

            if (content.Id != null && missing.TryGetValue(content.Id, out var loss) && IsSameKey(loss.Node.ReadKey(), content.Id))
            {
                missing.Remove(content.Id);
                loss.IsFound = true;

                _report.Add(state.Collection, loss.Node.Position.PageID, PageType.Index, $"The document of {Describe(loss.Node, true)} was read through another index, because it was not found at {loss.Node.DataBlock}: {loss.Reason}");
            }

            return this.Return(state, node, false, block, content);
        }

        private BsonDocument Return(State state, IndexNodeV7 node, bool primary, DataBlockV7 block, Content content)
        {
            _accounted.Add(block.Place);

            if (content.Bytes.Data == null)
            {
                // nothing is damaged: the user can shorten the document in v4, but not after an upgrade without it
                throw new LiteException(0, $"The document of {Describe(node, primary)} in collection `{ReportV7.Shorten(state.Collection)}` has {content.Bytes.Length} bytes, and the limit of this version is {MAX_DOCUMENT_SIZE} bytes. Make it smaller or delete it with LiteDB v4, then upgrade again.");
            }

            var doc = content.Document;

            // change _id PK in _chunks collection
            if (state.Collection == "_chunks")
            {
                if (TryConvertChunkId(content.Id, out var chunkId) == false)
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
            if (block.IsExtended || _indexes.IsContested(block.Position)) this.Remember(block, content);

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

        /// <summary>
        /// Decode a document, unless it is known to be damaged or to have another _id than the wanted one
        /// </summary>
        private Content ReadContent(State state, DataBlockV7 block, BsonValue wanted)
        {
            var known = this.GetKnown(block);

            if (known != null && (known.Error != null || (wanted != null && IsSameKey(wanted, known.Id) == false))) return known;

            if (block.IsExtended && state != null && state.Chains.Contains(block.ExtendPageID))
            {
                return new Content { Error = PageV7.Damaged($"its extend page {block.ExtendPageID} belongs to the document at {_chains[block.ExtendPageID]}") };
            }

            var content = new Content();

            try
            {
                content.Bytes = _data.Read(block);

                if (content.Bytes.Data == null)
                {
                    content.Id = wanted;
                    return content;
                }

                content.Document = BsonSerializer.Deserialize(content.Bytes.Data);

                var id = content.Document["_id"];

                if (id.IsNull || id.IsMinValue || id.IsMaxValue) throw PageV7.Damaged($"its _id has type {id.Type}");

                var length = IndexNode.GetKeyLength(id, true);

                if (length > MAX_INDEX_KEY_LENGTH) throw PageV7.Damaged($"its _id has {length} bytes, more than an index key can have");

                content.Id = id;
            }
            catch (Exception ex) when (ex is IOException == false && ex is OutOfMemoryException == false)
            {
                content.Document = null;
                content.Error = ex;
            }

            return content;
        }

        private static AddressV7 GetContentKey(DataBlockV7 block) =>
            block.IsExtended ? new AddressV7(block.ExtendPageID, ushort.MaxValue) : block.Place;

        private Content GetKnown(DataBlockV7 block) => _known.TryGetValue(GetContentKey(block), out var content) ? content : null;

        private void Remember(DataBlockV7 block, Content content)
        {
            // an error that depends on the collection is not a fact about the content
            if (content.Error != null && content.Bytes == null && _chains.ContainsKey(block.ExtendPageID)) return;

            var bytes = new DocumentBytesV7 { Length = content.Bytes?.Length ?? 0, IsDoubtful = content.Bytes?.IsDoubtful == true };

            _known[GetContentKey(block)] = new Content { Id = content.Id, Bytes = bytes, Error = content.Error };
        }

        private void AddLoss(State state, IndexNodeV7 node, bool primary, string reason, Exception error = null, bool isPageLoss = false)
        {
            // several entries of the other indexes can name the same document
            if (state.LostAddresses.Add(node.DataBlock) == false && primary == false) return;

            state.Losses.Add(new Loss { Node = node, Primary = primary, Reason = reason, Error = error, IsPageLoss = isPageLoss });
        }

        private void ReportLosses(State state)
        {
            foreach (var loss in state.Losses.Where(x => x.IsPageLoss == false && x.IsFound == false))
            {
                var address = loss.Node.DataBlock;
                var message = loss.Error == null ?
                    $"The document of {Describe(loss.Node, loss.Primary)} was not found at {address}: {loss.Reason}" :
                    $"The document of {Describe(loss.Node, loss.Primary)} at {address} cannot be read: {loss.Reason}";

                _report.Add(state.Collection, address.PageID, PageType.Data, message, loss.Error);
            }

            foreach (var group in state.Losses.Where(x => x.IsPageLoss && x.IsFound == false).GroupBy(x => new { x.Node.DataBlock.PageID, x.Reason }))
            {
                foreach (var part in Split(group))
                {
                    var names = part.Select(x => $"{x.Node.DataBlock} for {Describe(x.Node, x.Primary)}");

                    _report.Add(state.Collection, group.Key.PageID, PageType.Data, $"{part.Count} document(s) of collection `{state.Collection}` were not found on page {group.Key.PageID}, because {group.Key.Reason}: {string.Join(", ", names)}");
                }
            }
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

            foreach (var part in Split(page.Blocks.Where(x => _accounted.Add(x.Place))))
            {
                var names = part.Select(x =>
                {
                    var id = this.ReadContent(null, x, null).Id;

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

        private static IEnumerable<List<T>> Split<T>(IEnumerable<T> items)
        {
            var part = new List<T>();

            foreach (var item in items)
            {
                part.Add(item);

                if (part.Count < ITEMS_PER_REPORT) continue;

                yield return part;
                part = new List<T>();
            }

            if (part.Count > 0) yield return part;
        }

        private static bool TryConvertChunkId(BsonValue id, out BsonValue chunkId)
        {
            chunkId = null;

            if (id.IsString == false) return false;

            var parts = id.AsString.Split('\\');

            if (parts.Length < 2 || !int.TryParse(parts[1], out var n)) return false;

            chunkId = new BsonDocument
            {
                ["f"] = parts[0],
                ["n"] = n
            };

            return IndexNode.GetKeyLength(chunkId, true) <= MAX_INDEX_KEY_LENGTH;
        }

        private static bool IsSameKey(BsonValue key, BsonValue id)
        {
            if (key is null || id is null) return false;

            // the index stores ticks, the document stores milliseconds
            if (key.IsDateTime && id.IsDateTime)
            {
                return key.AsDateTime.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond ==
                    id.AsDateTime.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond;
            }

            return key.Type == id.Type && key.CompareTo(id, Collation.Binary) == 0;
        }

        private static string Describe(IndexNodeV7 node, bool primary)
        {
            var key = node.ReadKey();

            return $"index entry {node.Position}" + (key is null ? " (unreadable key)" : primary ? $" (_id {ReportV7.Shorten(key)})" : $" (key {ReportV7.Shorten(key)})");
        }
    }
}
