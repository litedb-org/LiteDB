using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        private readonly Dictionary<uint, List<uint>> _collectionsVectorPages = new Dictionary<uint, List<uint>>();

        // Pages that could not be read when the file was opened. Any of them can be an index page of any collection,
        // so a missing index entry proves nothing. Damage in pages of a known collection is in its BlockOwners.
        private bool _hasUnreadablePages;

        /// <summary>
        /// Tells the first blocks of documents from those of vectors. A vector that is too long for its index node is
        /// stored in the data pages of the collection, in blocks that look like those of a document. Its bytes can
        /// be anything and must never be read as a document.
        /// </summary>
        private sealed class BlockOwners
        {
            private const int MaxBytesPerBlock = DataService.MAX_DATA_BYTES_PER_PAGE & ~3; // as VectorIndexService.StoreVector

            private readonly HashSet<ulong> _documents = new HashSet<ulong>();
            private readonly Dictionary<ulong, bool> _vectors = new Dictionary<ulong, bool>(); // whether an index refers to its document
            private readonly Dictionary<ulong, Turn> _deferred = new Dictionary<ulong, Turn>();
            private readonly HashSet<int> _vectorBytes = new HashSet<int>();
            private bool _dimensionsUnknown;
            private Turn _turn;

            /// <summary>When a block is read: the better its owner is known, the earlier.</summary>
            private enum Turn { First, OfDocumentAndVector, OfNobody, OfVector }

            /// <summary>Documents that were read from blocks without a clear owner.</summary>
            public int Unconfirmed { get; private set; }

            /// <summary>Blocks left out as vectors although the collection has no vector index of their size.</summary>
            public int Skipped { get; private set; }

            /// <summary>Blocks left out as vectors although they start as documents do.</summary>
            public int SkippedDocuments { get; private set; }

            /// <summary>Whether all index pages of the collection were read without damage.</summary>
            public bool CompleteIndexes { get; private set; } = true;

            /// <summary>The collection has nodes of a vector index, but no such index.</summary>
            public bool HasLostIndex { get; set; }

            public void SetIncomplete() => this.CompleteIndexes = false;

            public void AddDocument(PageAddress address) => _documents.Add(Key(address));

            /// <summary>
            /// Call this after all <see cref="AddDocument"/>. A vector is confirmed when the indexes are complete and one of
            /// them has its document. Outdated nodes can refer to the same block: one that is confirmed is enough.
            /// </summary>
            public void AddVector(PageAddress address, PageAddress document)
            {
                _vectors.TryGetValue(Key(address), out var indexedDocument);
                _vectors[Key(address)] = indexedDocument || _documents.Contains(Key(document));
            }

            public void AddDimensions(ushort dimensions) => _vectorBytes.Add(dimensions * sizeof(float));

            public void SetDimensionsUnknown() => _dimensionsUnknown = true;

            /// <summary>
            /// All data pages, then those with deferred blocks once more. What an index refers to comes first, and what
            /// only a vector node refers to is in <see cref="GetPossibleVectors"/>, so that neither an older copy nor a
            /// vector can take the _id of a stored document.
            /// </summary>
            public IEnumerable<uint> OrderPages(List<uint> dataPages)
            {
                foreach (var page in dataPages) yield return page;

                for (_turn = Turn.OfDocumentAndVector; _turn < Turn.OfVector; _turn++)
                {
                    var pages = _deferred.Where(x => x.Value == _turn).Select(x => (uint)(x.Key >> 8)).Distinct().OrderBy(x => x).ToArray();

                    foreach (var page in pages) yield return page;
                }
            }

            /// <summary>The blocks that start as documents do, although only a vector node refers to them.</summary>
            public IEnumerable<PageAddress> GetPossibleVectors() =>
                _deferred.Where(x => x.Value == Turn.OfVector).Select(x => x.Key).OrderBy(x => x).Select(x => new PageAddress((uint)(x >> 8), (byte)x)).ToArray();

            /// <summary>A vector node refers to this block and no other index does.</summary>
            public bool IsOnlyOfVector(PageAddress address) => _vectors.ContainsKey(Key(address)) && !_documents.Contains(Key(address));

            /// <summary>Whether this slot is to be looked at now.</summary>
            public bool Includes(PageAddress address) => _turn == Turn.First || _deferred.TryGetValue(Key(address), out var turn) && turn == _turn;

            /// <summary>
            /// Whether to read this first block now as a document. A page can be older than the others of a damaged file,
            /// so a vector node alone does not decide: the block must have the size of a vector as well. If it even
            /// starts as a document does, it is one that took the place of a vector, or a vector that looks so.
            /// The former is possible when the vector is not confirmed: then the block is read at the end.
            /// </summary>
            public bool IsToBeRead(PageAddress address, BufferSlice data, bool hasNextBlock)
            {
                if (_turn != Turn.First) return true;

                var key = Key(address);
                var ofDocument = _documents.Contains(key);
                var ofVector = _vectors.TryGetValue(key, out var indexedDocument) && HasVectorSize(data.Count, hasNextBlock);

                if (ofDocument && !ofVector) return true;

                if (ofDocument) _deferred[key] = Turn.OfDocumentAndVector;
                else if (!ofVector) _deferred[key] = Turn.OfNobody;
                else if (StartsAsDocument(data, hasNextBlock))
                {
                    if (CompleteIndexes && indexedDocument) this.SkippedDocuments++;
                    else _deferred[key] = Turn.OfVector;
                }
                else if (!_dimensionsUnknown && !_vectorBytes.Any(x => hasNextBlock ? x > MaxBytesPerBlock : x == data.Count)) this.Skipped++;

                return false;
            }

            // With a length that fits. This also finds documents that cannot be read, for example without their schema.
            private static bool StartsAsDocument(BufferSlice data, bool hasNextBlock)
            {
                var length = data.ReadInt32(0);
                if (length == CompactDocumentWriter.Magic) length = data.ReadInt32(6);

                return hasNextBlock ? length > data.Count && length <= MAX_DOCUMENT_SIZE : length >= 5 && length <= data.Count;
            }

            private static bool HasVectorSize(int bytes, bool hasNextBlock) => hasNextBlock
                ? bytes == MaxBytesPerBlock
                : bytes % sizeof(float) == 0 && bytes / sizeof(float) > VectorIndexNode.MaxInlineDimensions;

            public void CountDocument(PageAddress address)
            {
                if (_deferred.ContainsKey(Key(address))) this.Unconfirmed++;
            }

            private static ulong Key(PageAddress address) => ((ulong)address.PageID << 8) | address.Index;
        }

        /// <summary>Whether this block is not read as a document now: it is one of a vector, or its turn comes later.</summary>
        private bool IsVectorOrLater(DocumentScan scan, BufferSlice buffer, PageAddress address)
        {
            if (scan.Owners == null) return false;

            var data = ReadBlock(buffer, address, out var extend, out var nextBlock);

            if (extend || scan.Owners.IsToBeRead(address, data, !nextBlock.IsEmpty)) return false;

            // Its other blocks belong to no document and are not lost
            if (scan.Owners.IsOnlyOfVector(address)) this.UseVectorBlocks(scan, nextBlock);

            return true;
        }

        private void UseVectorBlocks(DocumentScan scan, PageAddress block)
        {
            // What is behind a block with a user was walked before
            while (!block.IsEmpty && !scan.BlockUsers.ContainsKey(block))
            {
                var page = this.ReadPage(block.PageID, out var pageInfo);

                this.EnsureAnswer(page, pageInfo);

                // the blocks behind the damage are reported as unused
                if (page.Fail || page.Value.PageType != PageType.Data || this.GetOwner(page.Value) != scan.ColID) return;

                try
                {
                    ReadBlock(page.Value.Buffer, block, out var extend, out var nextBlock);

                    if (!extend) return;

                    scan.BlockUsers[block] = BsonValue.Null;
                    block = nextBlock;
                }
                catch (LiteException)
                {
                    return; // the scan reports it
                }
            }
        }

        /// <summary>
        /// Reads the owners of the data blocks, or returns null for a collection that has no vector index.
        /// </summary>
        private BlockOwners ReadBlockOwners(uint colID)
        {
            var owners = new BlockOwners();

            if (!this.MayHaveVectorIndex(colID, owners))
            {
                if (!_collectionsVectorPages.ContainsKey(colID)) return null;
                owners.HasLostIndex = true;
            }

            this.ReadSegments(_collectionsIndexPages, colID, owners, segment =>
            {
                // a slice does not check its end: a slot that is too short would show the bytes of its neighbor
                ENSURE(segment.Count >= IndexNode.MIN_LENGTH, "Index node has only {0} bytes", segment.Count);

                // head and tail refer to no document
                var address = segment.ReadPageAddress(IndexNode.P_DATA_BLOCK);
                if (!address.IsEmpty) owners.AddDocument(address);
            });

            this.ReadSegments(_collectionsVectorPages, colID, owners, segment =>
            {
                if (VectorIndexNode.TryReadExternalVector(segment, out var address, out var document)) owners.AddVector(address, document);
            });

            // A damaged slot can invalidate even the references read earlier on the same vector page.
            if (_hasUnreadablePages) owners.SetIncomplete();
            return owners;
        }

        // The vector pages themselves can be unreadable. Without its collection page nothing is known about a collection.
        private bool MayHaveVectorIndex(uint colID, BlockOwners owners)
        {
            var result = this.ReadPage(colID, out var pageInfo);

            if (result.Fail)
            {
                this.ReportUnreadableCollection(result.Exception, pageInfo, owners);
                return true;
            }

            try
            {
                var page = new CollectionPage(result.Value.Buffer);

                // damaged entries do not throw: the page leaves them out
                if (page.HasDamagedVectorMetadata)
                {
                    owners.SetIncomplete();
                    owners.SetDimensionsUnknown();

                    // LoadIndexes names each index without metadata, unless the page was intact at that time
                    if (!_errors.Any(x => x.PageID == colID)) this.HandleError($"Damaged vector metadata: {page.VectorMetadataFault}", pageInfo);
                }

                foreach (var index in page.GetVectorIndexes()) owners.AddDimensions(index.Metadata.Dimensions);

                return page.GetCollectionIndexes().Any(x => x.IndexType == 1);
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                this.ReportUnreadableCollection(ex, pageInfo, owners);
                return true;
            }
        }

        /// <summary>
        /// The page can have been readable when the file was opened. Damage that was reported then is not reported again,
        /// but a failure that says nothing about the stored bytes always stops the rebuild.
        /// </summary>
        private void ReportUnreadableCollection(Exception exception, PageInfo pageInfo, BlockOwners owners)
        {
            owners.SetIncomplete();
            owners.SetDimensionsUnknown();

            if (!StorageDamage.IsDamage(exception) || !_errors.Any(x => x.PageID == pageInfo.PageID && x.Message == exception.Message))
            {
                this.HandleError(exception, pageInfo);
            }
        }

        private void ReadSegments(Dictionary<uint, List<uint>> pages, uint colID, BlockOwners owners, Action<BufferSlice> read)
        {
            if (!pages.TryGetValue(colID, out var list)) return;

            foreach (var pageID in list)
            {
                var page = this.ReadPage(pageID, out var pageInfo);

                if (page.Fail)
                {
                    owners.SetIncomplete();
                    this.ReportOnce(page.Exception, pageInfo);
                    continue;
                }

                var highest = page.Value.HighestIndex == byte.MaxValue ? -1 : page.Value.HighestIndex; // -1: no slots
                var used = 0;
                var buffer = page.Value.Buffer;
                Exception first = null;
                var count = 0;

                for (var i = 0; i <= highest; i++)
                {
                    try
                    {
                        var position = buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i));
                        var length = buffer.ReadUInt16(BasePage.CalcLengthAddr((byte)i));

                        if (position == 0) continue; // empty slot

                        used++;
                        ENSURE(length > 0 && position + length < PAGE_SIZE, "Invalid footer ref position {0} with length {1}", position, length);

                        read(buffer.Slice(position, length));
                    }
                    catch (Exception ex)
                    {
                        first ??= ex;
                        count++;
                    }
                }

                // one entry for each page: a damaged one can have 255 bad slots
                if (count > 0)
                {
                    owners.SetIncomplete();
                    this.ReportOnce($"{count} entries of the page could not be read. First: {first.Message}", pageInfo);
                }
                else if (used != page.Value.ItemsCount)
                {
                    // the engine always changes both together, so entries are missing or do not belong here
                    owners.SetIncomplete();
                    this.ReportOnce($"The page counts {page.Value.ItemsCount} items but has {used} slots in use.", pageInfo);
                }
            }
        }

        /// <summary>The scan reports damaged index pages too, and says more about them.</summary>
        private void ReportOnce(Exception exception, PageInfo pageInfo)
        {
            if (!StorageDamage.IsDamage(exception) || !_errors.Any(x => x.PageID == pageInfo.PageID)) this.HandleError(exception, pageInfo);
        }

        private void ReportOnce(string message, PageInfo pageInfo)
        {
            if (!_errors.Any(x => x.PageID == pageInfo.PageID)) this.HandleError(message, pageInfo);
        }

        private void ReportUnclearOwners(BlockOwners owners, string collection, uint colID)
        {
            if (owners == null) return;

            var pageInfo = new PageInfo { PageID = colID, ColID = colID };

            if (owners.Unconfirmed > 0)
            {
                this.HandleError(
                    $"{owners.Unconfirmed} document(s) of '{collection}' were recovered from data blocks without a clear owner: " +
                    "no index refers to them, or a vector index refers to them as well. " +
                    "Check them: they can be deleted documents, or parts of vectors.", pageInfo);
            }

            if (owners.Skipped > 0)
            {
                this.HandleError(
                    $"{owners.Skipped} data block(s) of '{collection}' were left out as vectors, " +
                    "but the collection has no vector index of their size.", pageInfo);
            }
            else if (owners.HasLostIndex)
            {
                this.HandleError($"Collection '{collection}' has nodes of a vector index, but no such index: it is lost", pageInfo);
            }

            if (owners.SkippedDocuments > 0)
            {
                this.HandleError(
                    $"{owners.SkippedDocuments} data block(s) of '{collection}' were left out as vectors, because a vector index refers to them, " +
                    "but they start as documents do. If the vector index is outdated, these documents are missing.", pageInfo);
            }
        }
    }
}
