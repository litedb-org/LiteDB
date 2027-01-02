using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        private DocumentScan _scan;

        // the blocks of the document that was read last
        private HashSet<PageAddress> _documentBlocks;

        /// <summary>What the scan of one collection found so far.</summary>
        private sealed class DocumentScan
        {
            public string Collection;
            public uint ColID;
            public BlockOwners Owners;
            public readonly HashSet<BsonValue> UniqueIDs = new HashSet<BsonValue>();
            public readonly HashSet<PageAddress> Visited = new HashSet<PageAddress>();
            public readonly Dictionary<PageAddress, FileReaderError> Lost = new Dictionary<PageAddress, FileReaderError>();

            // Hash of the _id that the primary key has for an address
            public readonly Dictionary<PageAddress, int> Keys = new Dictionary<PageAddress, int>();
            public HashSet<int> KeyHashes;
            public readonly List<PageAddress> Doubtful = new List<PageAddress>();
            public readonly Dictionary<PageAddress, BsonValue> UnconfirmedIDs = new Dictionary<PageAddress, BsonValue>();

            // Of these, the ones that the primary key has in another form, and the pages where it has other documents
            public readonly HashSet<PageAddress> Rewritten = new HashSet<PageAddress>();
            public readonly HashSet<uint> DoubtfulPages = new HashSet<uint>();

            // The _ids of UnconfirmedIDs that the primary key has at another address
            public SortedSet<BsonValue> MovedIDs;

            // Continuation blocks and the document that uses them
            public readonly Dictionary<PageAddress, BsonValue> BlockUsers = new Dictionary<PageAddress, BsonValue>();
            public readonly HashSet<PageAddress> Continuations = new HashSet<PageAddress>();

            // The same as UniqueIDs in the collation of the new file, once a damaged _id is possible
            public SortedSet<BsonValue> CollatedIDs;

            // The ones of kept documents that the primary key does not have, in the same collation
            public SortedSet<BsonValue> UnprovenIDs;
        }

        public IEnumerable<BsonDocument> GetDocuments(string collection)
        {
            if (!_collections.TryGetValue(collection, out var colID)) yield break;

            var scan = _scan = new DocumentScan { Collection = collection, ColID = colID };

            if (_collectionsIndexPages.TryGetValue(colID, out var indexPages))
            {
                var slots = new HashSet<byte>();

                foreach (var entry in indexPages.SelectMany(x => this.ReadPrimaryKeys(x, slots))) scan.Keys[entry.Value] = entry.Key.GetHashCode();

                this.ReportLostIndexes(scan, slots);
            }

            if (!_collectionsDataPages.TryGetValue(colID, out var dataPages)) dataPages = new List<uint>();

            // null unless the data pages can hold vectors too
            var owners = scan.Owners = this.ReadBlockOwners(colID);

            foreach (var dataPage in owners == null ? dataPages : owners.OrderPages(dataPages))
            {
                var page = this.ReadPage(dataPage, out var pageInfo);

                if (page.Fail)
                {
                    this.HandleError(page.Exception, pageInfo);
                    continue;
                }

                // no items
                if (page.Value.ItemsCount == 0 || page.Value.HighestIndex == byte.MaxValue) continue;

                for (int i = 0; i <= page.Value.HighestIndex; i++)
                {
                    var address = new PageAddress(dataPage, (byte)i);

                    if (owners != null && !owners.Includes(address)) continue;

                    var doc = this.ReadScanned(scan, page.Value.Buffer, address, pageInfo);

                    if (doc != null) yield return doc;
                }
            }

            if (scan.UnconfirmedIDs.Count > 0) this.CompareUnconfirmedIDs(scan, indexPages);

            // The primary key has another _id for these, or none: the document that has this one by right comes first
            foreach (var address in scan.Doubtful.OrderBy(x => !scan.Rewritten.Contains(x)))
            {
                var page = this.ReadPage(address.PageID, out var pageInfo).GetValue();
                var doc = this.ReadScanned(scan, page.Buffer, address, pageInfo, last: true);

                if (doc != null) yield return doc;
            }

            foreach (var doc in this.GetMissedDocuments(scan))
            {
                yield return doc;
            }

            // What may be a vector comes last: it must not take the _id of a stored document
            foreach (var address in owners?.GetPossibleVectors() ?? Enumerable.Empty<PageAddress>())
            {
                var page = this.ReadPage(address.PageID, out var pageInfo).GetValue();
                var doc = this.ReadScanned(scan, page.Buffer, address, pageInfo, last: true);

                if (doc != null) yield return doc;
            }

            this.ReportUnusedBlocks(scan);
            this.ReportUnclearOwners(owners, collection, colID);
        }

        /// <summary>
        /// Read the document that starts in this slot. Returns null for every other slot, and when it is lost.
        /// </summary>
        private BsonDocument ReadScanned(DocumentScan scan, BufferSlice buffer, PageAddress address, PageInfo pageInfo, bool last = false)
        {
            var reports = _errors.Count;

            // try/catch block per dataBlock extend=false
            try
            {
                // empty slot
                if (buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0) return null;

                if (!last && this.IsVectorOrLater(scan, buffer, address)) return null;

                var doc = this.ReadDocument(scan.Collection, scan.ColID, buffer, address, ref pageInfo, out var extend, skipExtend: true);

                if (extend)
                {
                    // only the first block starts a document
                    scan.Continuations.Add(address);
                    return null;
                }

                scan.Visited.Add(address);

                var id = doc["_id"];

                EnsureValidID(id);

                var isConfirmed = scan.Keys.TryGetValue(address, out var key) && key == id.GetHashCode() || scan.Rewritten.Contains(address);

                if (!last && !isConfirmed && scan.Keys.Count > 0)
                {
                    scan.Doubtful.Add(address);
                    scan.UnconfirmedIDs[address] = id;

                    // It is read again, which gives the same reports
                    while (_errors.Count > reports) _errors.RemoveAt(_errors.Count - 1);

                    return null;
                }

                ENSURE(!_strayDocuments.Contains(address), "Document {0} is not kept: its page belongs to another collection or was replaced, and the primary key does not have it", id);
                ENSURE(this.AddID(scan, id, isConfirmed), "Duplicated _id value: {0}", id);

                this.UseBlocks(scan, id, address);

                scan.Owners?.CountDocument(address);

                return doc;
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                scan.Visited.Add(address);
                this.HandleError(ex, pageInfo);

                // The report covers the blocks that were read before the damage
                foreach (var block in _documentBlocks ?? new HashSet<PageAddress>())
                {
                    if (block != address && _documentBlocks.Contains(address) && !scan.BlockUsers.ContainsKey(block)) scan.BlockUsers[block] = BsonValue.Null;
                }

                scan.Lost[address] = _errors[_errors.Count - 1];

                return null;
            }
        }

        private static void EnsureValidID(BsonValue id)
        {
            ENSURE(!(id == BsonValue.Null || id == BsonValue.MinValue || id == BsonValue.MaxValue), "Invalid _id value: {0}", id);
            ENSURE(IndexNode.IsValidKey(id), "Invalid _id value of {0} bytes", IndexNode.GetKeyLength(id, true));
        }

        /// <summary>
        /// The new file compares keys with its collation. An _id that no key confirms can be damaged, and equal another one
        /// only there. Confirmed ones are never dropped: when they collide, the caller asked for another collation.
        /// </summary>
        private bool AddID(DocumentScan scan, BsonValue id, bool isConfirmed)
        {
            if (!isConfirmed && scan.CollatedIDs == null) scan.CollatedIDs = new SortedSet<BsonValue>(scan.UniqueIDs, this.Collation);

            var isNew = scan.CollatedIDs?.Contains(id) != true;

            if (!isNew && !isConfirmed) return false;
            if (!scan.UniqueIDs.Add(id)) return false;

            scan.CollatedIDs?.Add(id);
            if (!isConfirmed && scan.Keys.Count > 0) (scan.UnprovenIDs ??= new SortedSet<BsonValue>(this.Collation)).Add(id);

            return true;
        }

        /// <summary>
        /// A damaged link can lead to a block of another document, whose content can fit. Nothing tells which of the two
        /// documents is right, so keep and report both.
        /// </summary>
        private void UseBlocks(DocumentScan scan, BsonValue id, PageAddress address)
        {
            foreach (var block in _documentBlocks)
            {
                if (block == address) continue;

                if (scan.BlockUsers.TryGetValue(block, out var other) && !other.IsNull)
                {
                    this.HandleError($"Documents {other} and {id} both use data block {block}: one of them has the wrong content", new PageInfo { PageID = block.PageID, ColID = scan.ColID });
                }
                else
                {
                    scan.BlockUsers[block] = id;
                }
            }
        }

        /// <summary>
        /// Read the document that starts at this address. Any damage throws; <paramref name="pageInfo"/> then names its page.
        /// </summary>
        private BsonDocument ReadDocument(string collection, uint colID, BufferSlice buffer, PageAddress address,
            ref PageInfo pageInfo, out bool extend, bool skipExtend = false, bool useReplaced = false)
        {
            var data = ReadBlock(buffer, address, out extend, out var nextBlock);

            if (extend && skipExtend) return null;

            // merge all data block content into a single memory stream and read bson document
            using (var mem = new MemoryStream())
            {
                // write first block
                mem.Write(data.Array, data.Offset, data.Count);

                var visited = _documentBlocks = new HashSet<PageAddress> { address };
                var holder = buffer; // the page and address of the block that has the current link
                var holderAddress = address;
                Exception damagedLink = null;
                var isSound = true;
                var damagedPage = pageInfo;

                try
                {
                    while (nextBlock.IsEmpty == false)
                    {
                        if (!visited.Add(nextBlock) || mem.Length > MAX_DOCUMENT_SIZE) throw new InvalidDataException("Document block cycle/size limit.");
                        // read next page block
                        var current = nextBlock;
                        var nextPage = this.ReadContinuation(address, current, colID, useReplaced, out data, out nextBlock, out var damage, out var nextInfo);

                        if (damage != null && damagedLink == null)
                        {
                            damagedLink = damage;
                            damagedPage = nextInfo;
                            isSound = IsSoundSlot(nextPage, current);
                        }

                        holder = nextPage;
                        holderAddress = current;

                        // write data on memorystream
                        mem.Write(data.Array, data.Offset, data.Count);
                    }
                }
                catch (Exception ex) when (StorageDamage.IsDamage(ex))
                {
                    // The document can end before the damaged link
                    damagedLink ??= ex;
                    isSound &= IsSoundSlot(holder, holderAddress);
                }

                // read all data array in bson document. Dates stay in UTC: local time cannot name every instant
                using (var r = new BufferReader(mem.ToArray(), true) { DocumentAddress = address })
                {
                    var result = DocumentStorageCodec.Read(r, null, () => ReadSchemas(colID), true, collection, address);

                    // Another page can be in the place of one of the others
                    if ((result.Fail || !isSound) && !useReplaced && !_checksums.Enabled && visited.Any(x => x.PageID != address.PageID && _logIndexMap.ContainsKey(x.PageID)))
                    {
                        var replacedInfo = pageInfo;

                        try
                        {
                            var document = this.ReadDocument(collection, colID, buffer, address, ref replacedInfo, out extend, useReplaced: true);
                            pageInfo = replacedInfo;
                            return document;
                        }
                        catch (Exception ex) when (StorageDamage.IsDamage(ex))
                        {
                            _documentBlocks = visited;
                        }
                    }

                    if (damagedLink != null)
                    {
                        // A damaged slot gives a wrong link and shifted content, which can still fit
                        if (result.Fail || !isSound)
                        {
                            pageInfo = damagedPage;
                            ExceptionDispatchInfo.Capture(damagedLink).Throw();
                        }

                        pageInfo = damagedPage;

                        this.HandleError(new LiteException(LiteException.INVALID_DATAFILE_STATE, damagedLink,
                            "Document {0} at {1} is kept in spite of damage: {2}", result.Value["_id"], address, damagedLink.Message), pageInfo);
                    }

                    return result.GetValue();
                }
            }
        }

        /// <summary>
        /// Read a block that is not the first one of its document. Returns its page, and in <paramref name="damage"/> why
        /// that is doubtful.
        /// </summary>
        private BufferSlice ReadContinuation(PageAddress document, PageAddress address, uint colID, bool useReplaced, out BufferSlice data, out PageAddress nextBlock, out Exception damage, out PageInfo pageInfo)
        {
            var page = this.ReadPage(address.PageID, out pageInfo, true).GetValue();
            bool isExtend;

            // A page of this collection can be another one without any sign in its header
            if (useReplaced ? this.IsReplaced(address.PageID, colID) || this.WasUnchanged(document, address.PageID) :
                page.PageType == PageType.Data && this.GetOwner(page) == colID && this.IsReplaced(address.PageID, colID))
            {
                foreach (var version in this.GetReplacedVersions(address.PageID, colID))
                {
                    if (version.Buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0) break;

                    data = ReadBlock(version.Buffer, address, out isExtend, out nextBlock);
                    if (!isExtend || (!this.IsReplaced(address.PageID, colID) && !this.IsPrevious(version.PageInfo)) || HasBlock(page.Buffer, address, data, nextBlock)) break;

                    pageInfo = version.PageInfo;
                    damage = new LiteException(LiteException.INVALID_DATAFILE_STATE, "The last version of page {0} in the log is not the right one, so a block comes from an older one", address.PageID);

                    return version.Buffer;
                }
            }

            data = ReadBlock(page.Buffer, address, out isExtend, out nextBlock);
            damage = this.CheckContinuation(page, address, colID, isExtend, data);

            return page.Buffer;
        }

        /// <summary>
        /// A continuation block is used although one field around it is damaged, as long as the others tell that it belongs
        /// to this document. Returns that damage, or null for an intact block, and throws when the block can be another one.
        /// </summary>
        private Exception CheckContinuation(BasePage page, PageAddress address, uint colID, bool isExtend, BufferSlice data)
        {
            var damages = new List<string>();

            if (page.PageID != address.PageID) damages.Add($"stores page ID {page.PageID}");
            if (page.PageType != PageType.Data) damages.Add($"is a {page.PageType} page");
            if (page.ItemsCount == 0) damages.Add("counts no items");

            var owner = this.GetOwner(page);

            if (owner != colID)
            {
                // The page of another collection holds the documents of that one
                ENSURE(!_collections.ContainsValue(owner), "Invalid ColID in this page (expected {0}, get {1})", colID, owner);
                damages.Add($"belongs to collection page {owner}");
            }

            if (!isExtend)
            {
                // Without the flag it can be the first block of another document
                ENSURE(!IsDocumentStart(data), "Next datablock always be an extend. Invalid data block {0}", address);
                damages.Add($"has no extend flag at {address}");
            }

            if (damages.Count == 0) return null;

            ENSURE(damages.Count == 1, "Data block {0} is not a block of this document: its page {1}", address, string.Join(", ", damages));

            return new LiteException(LiteException.INVALID_DATAFILE_STATE, $"Page {address.PageID} {damages[0]}, but it holds a block of a document");
        }

        /// <summary>
        /// The block ends before the free space of its page and shares no byte with another one.
        /// </summary>
        private static bool IsSoundSlot(BufferSlice page, PageAddress address)
        {
            var position = page.ReadUInt16(BasePage.CalcPositionAddr(address.Index));
            var end = position + page.ReadUInt16(BasePage.CalcLengthAddr(address.Index));

            if (end > page.ReadUInt16(BasePage.P_NEXT_FREE_POSITION)) return false;

            for (var i = 0; i <= page[BasePage.P_HIGHEST_INDEX] && i < byte.MaxValue; i++)
            {
                var other = page.ReadUInt16(BasePage.CalcPositionAddr((byte)i));

                if (i == address.Index || other == 0) continue;

                if (other < end && other + page.ReadUInt16(BasePage.CalcLengthAddr((byte)i)) > position) return false;
            }

            return true;
        }

        private static bool HasBlock(BufferSlice page, PageAddress address, BufferSlice content, PageAddress next)
        {
            try
            {
                var data = ReadBlock(page, address, out var extend, out var link);

                return extend && link == next && data.Count == content.Count && data.ToArray().SequenceEqual(content.ToArray());
            }
            catch (LiteException)
            {
                return false;
            }
        }

        private static bool IsDocumentStart(BufferSlice data)
        {
            if (data.Count < 5) return false;

            var length = data.ReadInt32(0);

            return length == CompactDocumentWriter.Magic || (length >= 5 && length <= MAX_DOCUMENT_SIZE);
        }

        private static BufferSlice ReadBlock(BufferSlice page, PageAddress address, out bool extend, out PageAddress nextBlock)
        {
            // read segment position/length
            var position = page.ReadUInt16(BasePage.CalcPositionAddr(address.Index));
            var length = page.ReadUInt16(BasePage.CalcLengthAddr(address.Index));

            ENSURE(position >= PAGE_HEADER_SIZE && length > DataBlock.DATA_BLOCK_FIXED_SIZE && position + length < PAGE_SIZE,
                "Invalid footer ref position {0} with length {1} in data block {2}", position, length, address);

            // get segment slice
            var segment = page.Slice(position, length);

            // Another flag value is damage of the flag, or of the slot, which then starts somewhere in the content
            ENSURE(segment[DataBlock.P_EXTEND] <= 1 || IsSoundSlot(page, address), "Invalid footer ref position {0} in data block {1}", position, address);

            extend = segment.ReadBool(DataBlock.P_EXTEND);
            nextBlock = segment.ReadPageAddress(DataBlock.P_NEXT_BLOCK);

            return segment.Slice(DataBlock.P_BUFFER, segment.Count - DataBlock.P_BUFFER);
        }
    }
}
