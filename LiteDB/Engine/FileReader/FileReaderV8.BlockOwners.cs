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

        /// <summary>
        /// Tells the first blocks of documents from those of vectors. A vector that is too long for its index node is
        /// stored in the data pages of the collection, in blocks that look like those of a document. Its bytes can
        /// be anything and must never be read as a document.
        /// </summary>
        private sealed class BlockOwners
        {
            private readonly HashSet<ulong> _documents = new HashSet<ulong>();
            private readonly HashSet<ulong> _vectors = new HashSet<ulong>();
            private readonly HashSet<ulong> _deferred = new HashSet<ulong>();
            private bool _readsDeferred;

            /// <summary>Documents that were read from blocks without a known owner.</summary>
            public int Unconfirmed { get; private set; }

            public void AddDocument(PageAddress address) => _documents.Add(Key(address));

            public void AddVector(PageAddress address) => _vectors.Add(Key(address));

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
            public bool Includes(PageAddress address)
            {
                var key = Key(address);

                if (_readsDeferred) return _deferred.Contains(key);

                return !_vectors.Contains(key) || _documents.Contains(key);
            }

            /// <summary>
            /// Puts a first block off to the end if it is not clear that it belongs to a document: no index refers
            /// to it, or an index and a vector do.
            /// </summary>
            public bool Defer(PageAddress address)
            {
                if (_readsDeferred) return false;

                var key = Key(address);

                return (!_documents.Contains(key) || _vectors.Contains(key)) && _deferred.Add(key);
            }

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
            if (!_collectionsVectorPages.ContainsKey(colID) && !this.MayHaveVectorIndex(colID)) return null;

            var owners = new BlockOwners();

            this.ReadSegments(_collectionsIndexPages, colID, segment =>
            {
                // head and tail refer to no document
                var address = segment.ReadPageAddress(IndexNode.P_DATA_BLOCK);
                if (!address.IsEmpty) owners.AddDocument(address);
            });

            this.ReadSegments(_collectionsVectorPages, colID, segment =>
            {
                if (VectorIndexNode.TryReadExternalVector(segment, out var address)) owners.AddVector(address);
            });

            return owners;
        }

        // The vector pages themselves can be unreadable. Without its collection page nothing is known about a collection.
        private bool MayHaveVectorIndex(uint colID)
        {
            var result = this.ReadPage(colID, out _);

            if (result.Fail) return true;

            try
            {
                return new CollectionPage(result.Value.Buffer).GetCollectionIndexes().Any(x => x.IndexType == 1);
            }
            catch (Exception)
            {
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

        private void ReportUnconfirmed(BlockOwners owners, string collection, uint colID)
        {
            if (owners == null || owners.Unconfirmed == 0) return;

            this.HandleError(
                $"{owners.Unconfirmed} document(s) of '{collection}' were recovered from data blocks that no index refers to. " +
                "Check them: they can be deleted documents, or parts of vectors whose index page is damaged.",
                new PageInfo { PageID = colID, ColID = colID });
        }
    }
}
