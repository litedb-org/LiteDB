using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        public IEnumerable<BsonDocument> GetDocuments(string collection)
        {
            if (!_collections.ContainsKey(collection)) yield break;

            var colID = _collections[collection];
            var uniqueIDs = new HashSet<BsonValue>();
            var visited = new HashSet<PageAddress>();
            var lost = new Dictionary<PageAddress, FileReaderError>();

            if (!_collectionsDataPages.TryGetValue(colID, out var dataPages)) dataPages = new List<uint>();

            foreach (var dataPage in dataPages)
            {
                var page = this.ReadPage(dataPage, out var pageInfo);

                if (page.Fail)
                {
                    this.HandleError(page.Exception, pageInfo);
                    continue;
                }

                var buffer = page.Value.Buffer;
                var itemsCount = page.Value.ItemsCount;
                var highestIndex = page.Value.HighestIndex;

                // no items
                if (itemsCount == 0 || highestIndex == byte.MaxValue) continue;

                for (int i = 0; i <= highestIndex; i++)
                {
                    var address = new PageAddress(dataPage, (byte)i);
                    BsonDocument doc;

                    // try/catch block per dataBlock extend=false
                    try
                    {
                        // empty slot
                        if (buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0) continue;

                        doc = this.ReadDocument(collection, colID, buffer, address, ref pageInfo, out var extend, skipExtend: true);

                        if (extend) continue; // ignore extend block (start only in first data block)

                        visited.Add(address);

                        var id = doc["_id"];

                        ENSURE(!(id == BsonValue.Null || id == BsonValue.MinValue || id == BsonValue.MaxValue), "Invalid _id value: {0}", id);
                        ENSURE(uniqueIDs.Contains(id) == false, "Duplicated _id value: {0}", id);

                        uniqueIDs.Add(id);
                    }
                    // try/catch block per dataBlock extend=false
                    catch (Exception ex)
                    {
                        visited.Add(address);
                        this.HandleError(ex, pageInfo);
                        lost[address] = _errors[_errors.Count - 1];
                        doc = null;
                    }

                    if (doc != null)
                    {
                        yield return doc;
                    }
                }
            }

            foreach (var doc in this.GetMissedDocuments(collection, colID, visited, lost, uniqueIDs))
            {
                yield return doc;
            }
        }

        /// <summary>
        /// Read the document that starts at this address. Any damage throws; <paramref name="pageInfo"/> then names its page.
        /// </summary>
        private BsonDocument ReadDocument(string collection, uint colID, BufferSlice buffer, PageAddress address,
            ref PageInfo pageInfo, out bool extend, bool skipExtend = false)
        {
            var data = ReadBlock(buffer, address, out extend, out var nextBlock);

            if (extend && skipExtend) return null;

            // merge all data block content into a single memory stream and read bson document
            using (var mem = new MemoryStream())
            {
                // write first block
                mem.Write(data.Array, data.Offset, data.Count);

                var visited = new HashSet<PageAddress> { address };
                Exception damagedLink = null;
                var damagedPage = pageInfo;

                try
                {
                    while (nextBlock.IsEmpty == false)
                    {
                        if (!visited.Add(nextBlock) || mem.Length > MAX_DOCUMENT_SIZE) throw new InvalidDataException("Document block cycle/size limit.");
                        // read next page block
                        var nextPage = this.ReadPage(nextBlock.PageID, out var nextInfo, true).GetValue();
                        var current = nextBlock;

                        data = ReadBlock(nextPage.Buffer, current, out var isExtend, out nextBlock);

                        var damage = this.CheckContinuation(nextPage, current, colID, isExtend, data);

                        if (damage != null && damagedLink == null)
                        {
                            damagedLink = damage;
                            damagedPage = nextInfo;
                        }

                        // write data on memorystream
                        mem.Write(data.Array, data.Offset, data.Count);
                    }
                }
                catch (Exception ex) when (StorageDamage.IsDamage(ex))
                {
                    // The document can end before the damaged link
                    damagedLink ??= ex;
                }

                // read all data array in bson document
                using (var r = new BufferReader(mem.ToArray(), false) { DocumentAddress = address })
                {
                    var result = DocumentStorageCodec.Read(r, null, () => ReadSchemas(colID), false, collection, address);

                    if (damagedLink != null)
                    {
                        pageInfo = damagedPage;

                        if (result.Fail) ExceptionDispatchInfo.Capture(damagedLink).Throw();

                        this.HandleError(damagedLink, pageInfo);
                    }

                    return result.GetValue();
                }
            }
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

            extend = segment.ReadBool(DataBlock.P_EXTEND);
            nextBlock = segment.ReadPageAddress(DataBlock.P_NEXT_BLOCK);

            return segment.Slice(DataBlock.P_BUFFER, segment.Count - DataBlock.P_BUFFER);
        }
    }
}
