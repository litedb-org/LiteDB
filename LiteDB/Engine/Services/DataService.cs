using System;
using System.Collections.Generic;
using System.IO;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal class DataService
    {
        /// <summary>
        /// Get maximum data bytes[] that fit in 1 page = 8150
        /// </summary>
        public const int MAX_DATA_BYTES_PER_PAGE =
            PAGE_SIZE - // 8192
            PAGE_HEADER_SIZE - // [32 bytes]
            BasePage.SLOT_SIZE - // [4 bytes]
            DataBlock.DATA_BLOCK_FIXED_SIZE; // [6 bytes];

        private readonly Snapshot _snapshot;
        private readonly uint _maxItemsCount;

        public DataService(Snapshot snapshot, uint maxItemsCount)
        {
            _snapshot = snapshot;
            _maxItemsCount = maxItemsCount;
        }

        private Func<SchemaCatalog> _readSchemas;

        /// <summary>Schema catalog of the collection, loaded only when a compact document needs it.</summary>
        internal Func<SchemaCatalog> ReadSchemas => _readSchemas ??= () =>
        {
            this.IsReadingPage = true;
            var schemas = _snapshot.Schemas;
            this.IsReadingPage = false;
            return schemas;
        };

        /// <summary>
        /// Whether pages are being read for a document. It stays true when that fails, which tells the failure from a
        /// value that cannot be decoded: the exceptions can be the same.
        /// </summary>
        internal bool IsReadingPage { get; private set; }

        internal string CollectionName => _snapshot.CollectionName;

        internal Result<BsonDocument> ReadDocument(BufferReader reader, HashSet<string> fields, bool utcDate, PageAddress address) =>
            DocumentStorageCodec.Read(reader, fields, this.ReadSchemas, utcDate, this.CollectionName, address);

        internal void ReadMapped(BufferReader reader, MappedValues values, bool utcDate, PageAddress address) =>
            DocumentStorageCodec.ReadMapped(reader, values, this.ReadSchemas, utcDate, this.CollectionName, address);

        /// <summary>Read the document at this address. Bytes that no writer produces are reported as damage.</summary>
        internal BufferReader OpenReader(PageAddress address, bool utcDate = false)
        {
            ENSURE(address != PageAddress.Empty, "data block must be a valid block address");

            return new BufferReader(this.Read(address), utcDate) { DocumentAddress = address, AllowDeeperNesting = true };
        }

        /// <summary>
        /// Insert BsonDocument into new data pages
        /// </summary>
        public PageAddress Insert(BsonDocument doc)
        {
            using var plan = DocumentStorageCodec.PrepareWrite(doc, _snapshot);
            var bytesLeft = plan.EncodedLength;
            _snapshot.CheckVectorVersion(doc);

            var firstBlock = PageAddress.Empty;

            IEnumerable<BufferSlice> source()
            {
                var blockIndex = 0;
                DataBlock lastBlock = null;

                while (bytesLeft > 0)
                {
                    var bytesToCopy = Math.Min(bytesLeft, MAX_DATA_BYTES_PER_PAGE);
                    var dataPage = _snapshot.GetFreeDataPage(bytesToCopy + DataBlock.DATA_BLOCK_FIXED_SIZE);
                    var dataBlock = dataPage.InsertBlock(bytesToCopy, blockIndex++ > 0);

                    if (lastBlock != null)
                    {
                        lastBlock.SetNextBlock(dataBlock.Position);
                    }

                    if (firstBlock.IsEmpty) firstBlock = dataBlock.Position;

                    _snapshot.AddOrRemoveFreeDataList(dataPage);

                    yield return dataBlock.Buffer;

                    lastBlock = dataBlock;

                    bytesLeft -= bytesToCopy;
                }
            }

            // consume all source bytes to write BsonDocument direct into PageBuffer
            // must be fastest as possible
            using (var w = new BufferWriter(source()))
            {
                // already bytes count calculate at method start
                DocumentStorageCodec.Write(plan, w);
                w.Consume();
            }

            return firstBlock;
        }

        /// <summary>
        /// Update document using same page position as reference
        /// </summary>
        public void Update(CollectionPage col, PageAddress blockAddress, BsonDocument doc)
        {
            using var plan = DocumentStorageCodec.PrepareWrite(doc, _snapshot);
            var bytesLeft = plan.EncodedLength;
            _snapshot.CheckVectorVersion(doc);

            DataBlock lastBlock = null;
            var updateAddress = blockAddress;
            HashSet<PageAddress> extends = null;

            IEnumerable <BufferSlice> source()
            {
                var bytesToCopy = 0;

                while (bytesLeft > 0)
                {
                    // if last block contains new block sequence, continue updating
                    if (updateAddress.IsEmpty == false)
                    {
                        var dataPage = _snapshot.GetPage<DataPage>(updateAddress.PageID);
                        var currentBlock = dataPage.GetBlock(updateAddress.Index);

                        // A circular chain would overwrite the start of the document that is being written
                        if (currentBlock.Extend != (lastBlock != null) || (lastBlock != null && !(extends ??= new HashSet<PageAddress>()).Add(updateAddress)))
                        {
                            ENSURE(false, "data block {0} is not the next block of document {1}", updateAddress, blockAddress);
                        }

                        // try get full page size content (do not add DATA_BLOCK_FIXED_SIZE because will be added in UpdateBlock)
                        bytesToCopy = Math.Min(bytesLeft, dataPage.FreeBytes + currentBlock.Buffer.Count);

                        var updateBlock = dataPage.UpdateBlock(currentBlock, bytesToCopy);

                        _snapshot.AddOrRemoveFreeDataList(dataPage);

                        yield return updateBlock.Buffer;

                        lastBlock = updateBlock;

                        // go to next address (if exists)
                        updateAddress = updateBlock.NextBlock;
                    }
                    else
                    {
                        bytesToCopy = Math.Min(bytesLeft, MAX_DATA_BYTES_PER_PAGE);
                        var dataPage = _snapshot.GetFreeDataPage(bytesToCopy + DataBlock.DATA_BLOCK_FIXED_SIZE);
                        var insertBlock = dataPage.InsertBlock(bytesToCopy, true);

                        if (lastBlock != null)
                        {
                            lastBlock.SetNextBlock(insertBlock.Position);
                        }

                        _snapshot.AddOrRemoveFreeDataList(dataPage);

                        yield return insertBlock.Buffer;

                        lastBlock = insertBlock;
                    }

                    bytesLeft -= bytesToCopy;
                }

                // old document was bigger than current, must delete extend blocks
                if (lastBlock.NextBlock.IsEmpty == false)
                {
                    var nextBlockAddress = lastBlock.NextBlock;

                    lastBlock.SetNextBlock(PageAddress.Empty);

                    this.DeleteBlocks(nextBlockAddress, false, extends);
                }
            }

            // consume all source bytes to write BsonDocument direct into PageBuffer
            // must be fastest as possible
            using (var w = new BufferWriter(source()))
            {
                // already bytes count calculate at method start
                DocumentStorageCodec.Write(plan, w);
                w.Consume();
            }
        }

        /// <summary>
        /// Get all buffer slices that address block contains. Need use BufferReader to read document
        /// </summary>
        public IEnumerable<BufferSlice> Read(PageAddress address)
        {
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            while (address != PageAddress.Empty)
            {
                if (counter++ >= maxItemsCount) ENSURE(false, "Detected loop in data Read({0})", address);

                var dataPage = _snapshot.GetPage<DataPage>(address.PageID);

                var buffer = dataPage.ReadBlock(address.Index, out var extend, out var nextBlock);

                EnsureChain(dataPage, address, extend, counter == 1);

                yield return buffer;

                address = nextBlock;
            }
        }

        /// <summary>
        /// Advance a caller-owned data-block cursor without creating an iterator.
        /// </summary>
        internal bool TryRead(ref PageAddress address, ref ulong counter, out BufferSlice buffer)
        {
            if (address == PageAddress.Empty)
            {
                buffer = null;
                return false;
            }

            this.IsReadingPage = true;

            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            if (counter++ >= maxItemsCount) ENSURE(false, "Detected loop in data Read({0})", address);

            var dataPage = _snapshot.GetPage<DataPage>(address.PageID);

            buffer = dataPage.ReadBlock(address.Index, out var extend, out var nextBlock);
            EnsureChain(dataPage, address, extend, counter == 1);
            address = nextBlock;

            this.IsReadingPage = false;
            return true;
        }

        /// <summary>
        /// Delete all datablock that contains a document (can use multiples data blocks)
        /// </summary>
        public void Delete(PageAddress blockAddress) => this.DeleteBlocks(blockAddress, true, null);

        /// <summary>
        /// A damaged link can lead into another document: only its first block has no extend flag
        /// </summary>
        private static void EnsureChain(DataPage page, PageAddress address, bool extend, bool isFirst)
        {
            if (extend == isFirst) ENSURE(false, "data block {0} is {1} block of a document", new PageAddress(page.PageID, address.Index), isFirst ? "not the first" : "the first");
        }

        /// <summary>
        /// Delete a chain, or the rest of one whose <paramref name="kept"/> blocks were just written with new content.
        /// </summary>
        private void DeleteBlocks(PageAddress blockAddress, bool isFirst, HashSet<PageAddress> kept)
        {
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            // delete all document blocks
            while(blockAddress != PageAddress.Empty)
            {
                if (counter++ >= maxItemsCount) ENSURE(false, "Detected loop in data Delete({0})", blockAddress);
                if (kept != null && kept.Contains(blockAddress)) ENSURE(false, "data block {0} is linked twice in one document", blockAddress);

                var page = _snapshot.GetPage<DataPage>(blockAddress.PageID);
                var block = page.GetBlock(blockAddress.Index);

                EnsureChain(page, blockAddress, block.Extend, isFirst);
                isFirst = false;

                // delete block inside page
                page.DeleteBlock(blockAddress.Index);

                // fix page empty list (or delete page)
                _snapshot.AddOrRemoveFreeDataList(page);

                blockAddress = block.NextBlock;
            }
        }
    }
}
