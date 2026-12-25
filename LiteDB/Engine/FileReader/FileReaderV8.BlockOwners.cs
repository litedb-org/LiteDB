using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        private readonly Dictionary<uint, List<uint>> _collectionsIndexPages = new Dictionary<uint, List<uint>>();
        private readonly Dictionary<uint, List<uint>> _collectionsVectorPages = new Dictionary<uint, List<uint>>();

        private enum BlockContent
        {
            /// <summary>A document, or something whose owner nobody knows after all others were read.</summary>
            Document,

            /// <summary>A vector index refers to the block. It is a vector unless it can be read as a document.</summary>
            Vector,

            /// <summary>The owner is not clear: read at the end.</summary>
            Unclear
        }

        /// <summary>
        /// Tells the first blocks of documents from those of vectors. A vector that is too long for its index node is
        /// stored in the data pages of the collection, in blocks that look like those of a document. Its bytes can
        /// be anything and must never be read as a document.
        /// </summary>
        private sealed class BlockOwners
        {
            private const int MaxBytesPerBlock = DataService.MAX_DATA_BYTES_PER_PAGE & ~3; // as VectorIndexService.StoreVector

            private readonly HashSet<ulong> _documents = new HashSet<ulong>();
            private readonly Dictionary<ulong, bool> _vectors = new Dictionary<ulong, bool>(); // whether an index has the vector's document
            private readonly HashSet<ulong> _deferred = new HashSet<ulong>();
            private readonly HashSet<int> _vectorBytes = new HashSet<int>();
            private bool _dimensionsUnknown;
            private bool _readsDeferred;

            /// <summary>Documents that were read from blocks without a clear owner.</summary>
            public int Unconfirmed { get; private set; }

            /// <summary>Blocks left out as vectors although the collection has no vector index of their size.</summary>
            public int Skipped { get; private set; }

            /// <summary>Blocks left out as vectors although they can be read as documents.</summary>
            public int SkippedDocuments { get; private set; }

            public void AddDocument(PageAddress address) => _documents.Add(Key(address));

            /// <summary>Call this after all <see cref="AddDocument"/>.</summary>
            public void AddVector(PageAddress address, PageAddress document)
            {
                _vectors.TryGetValue(Key(address), out var confirmed);
                _vectors[Key(address)] = confirmed || _documents.Contains(Key(document));
            }

            public void AddDimensions(ushort dimensions) => _vectorBytes.Add(dimensions * sizeof(float));

            public void SetDimensionsUnknown() => _dimensionsUnknown = true;

            /// <summary>
            /// All data pages, then those with deferred blocks once more. What an index refers to comes first, so
            /// that nothing else can take the _id of a stored document.
            /// </summary>
            public IEnumerable<uint> OrderPages(List<uint> dataPages)
            {
                foreach (var page in dataPages) yield return page;

                _readsDeferred = true;

                foreach (var page in _deferred.Select(x => (uint)(x >> 8)).Distinct().OrderBy(x => x).ToArray()) yield return page;
            }

            /// <summary>Whether this slot is to be looked at now.</summary>
            public bool Includes(PageAddress address) => !_readsDeferred || _deferred.Contains(Key(address));

            /// <summary>
            /// What a first block holds. A page can be older than the others of a damaged file, so a vector node alone
            /// does not decide: the block must have the size of a vector as well.
            /// </summary>
            public BlockContent Classify(PageAddress address, int bytes, bool hasNextBlock)
            {
                if (_readsDeferred) return BlockContent.Document;

                var key = Key(address);
                var ofDocument = _documents.Contains(key);
                var ofVector = _vectors.ContainsKey(key) && HasVectorSize(bytes, hasNextBlock);

                if (ofDocument && !ofVector) return BlockContent.Document;
                if (ofVector && !ofDocument) return BlockContent.Vector;

                _deferred.Add(key);
                return BlockContent.Unclear;
            }

            /// <summary>
            /// Leaves out a block that is <see cref="BlockContent.Vector"/>. The bytes of a vector can form a document, but
            /// so can those of a document that took the place of a vector after an outdated page was written. Without
            /// an index entry for the document of the vector the latter is likely, and the block is read at the end.
            /// </summary>
            public void LeaveOut(PageAddress address, int bytes, bool hasNextBlock, bool isDocument)
            {
                var key = Key(address);

                if (isDocument && !_vectors[key]) _deferred.Add(key);
                else if (isDocument) this.SkippedDocuments++;
                else if (!_dimensionsUnknown && !_vectorBytes.Any(x => hasNextBlock ? x > MaxBytesPerBlock : x == bytes)) this.Skipped++;
            }

            private static bool HasVectorSize(int bytes, bool hasNextBlock) => hasNextBlock
                ? bytes == MaxBytesPerBlock
                : bytes % sizeof(float) == 0 && bytes / sizeof(float) > VectorIndexNode.MaxInlineDimensions;

            public void CountDocument()
            {
                if (_readsDeferred) this.Unconfirmed++;
            }

            private static ulong Key(PageAddress address) => ((ulong)address.PageID << 8) | address.Index;
        }

        private static void AddPage(Dictionary<uint, List<uint>> pages, BasePage page)
        {
            if (!pages.TryGetValue(page.ColID, out var list)) pages[page.ColID] = list = new List<uint>();

            list.Add(page.PageID);
        }

        /// <summary>
        /// Reads the owners of the data blocks, or returns null for a collection that has no vector index.
        /// </summary>
        private BlockOwners ReadBlockOwners(uint colID)
        {
            var owners = new BlockOwners();

            if (!this.MayHaveVectorIndex(colID, owners) && !_collectionsVectorPages.ContainsKey(colID)) return null;

            this.ReadSegments(_collectionsIndexPages, colID, segment =>
            {
                // head and tail refer to no document
                var address = segment.ReadPageAddress(IndexNode.P_DATA_BLOCK);
                if (!address.IsEmpty) owners.AddDocument(address);
            });

            this.ReadSegments(_collectionsVectorPages, colID, segment =>
            {
                if (VectorIndexNode.TryReadExternalVector(segment, out var address, out var document)) owners.AddVector(address, document);
            });

            return owners;
        }

        // The vector pages themselves can be unreadable. Without its collection page nothing is known about a collection.
        private bool MayHaveVectorIndex(uint colID, BlockOwners owners)
        {
            var result = this.ReadPage(colID, out _);

            if (result.Fail)
            {
                owners.SetDimensionsUnknown();
                return true;
            }

            try
            {
                var page = new CollectionPage(result.Value.Buffer);

                foreach (var index in page.GetVectorIndexes()) owners.AddDimensions(index.Metadata.Dimensions);

                return page.GetCollectionIndexes().Any(x => x.IndexType == 1);
            }
            catch (Exception)
            {
                owners.SetDimensionsUnknown();
                return true; // LoadIndexes reported it
            }
        }

        private void ReadSegments(Dictionary<uint, List<uint>> pages, uint colID, Action<BufferSlice> read)
        {
            if (!pages.TryGetValue(colID, out var list)) return;

            foreach (var pageID in list)
            {
                var page = this.ReadPage(pageID, out var pageInfo);

                if (page.Fail)
                {
                    this.HandleError(page.Exception, pageInfo);
                    continue;
                }

                if (page.Value.ItemsCount == 0 || page.Value.HighestIndex == byte.MaxValue) continue;

                var buffer = page.Value.Buffer;

                for (var i = 0; i <= page.Value.HighestIndex; i++)
                {
                    try
                    {
                        var position = buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i));
                        var length = buffer.ReadUInt16(BasePage.CalcLengthAddr((byte)i));

                        if (position == 0) continue; // empty slot

                        ENSURE(length > 0 && position + length < PAGE_SIZE, "Invalid footer ref position {0} with length {1}", position, length);

                        read(buffer.Slice(position, length));
                    }
                    catch (Exception ex)
                    {
                        this.HandleError(ex, pageInfo);
                    }
                }
            }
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

            if (owners.SkippedDocuments > 0)
            {
                this.HandleError(
                    $"{owners.SkippedDocuments} data block(s) of '{collection}' were left out as vectors, because a vector index refers to them, " +
                    "but they can be read as documents. If the vector index is outdated, these documents are missing.", pageInfo);
            }
        }
    }
}
