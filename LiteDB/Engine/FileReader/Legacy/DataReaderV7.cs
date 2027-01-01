using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// The stored bytes of a document of a v7 datafile
    /// </summary>
    internal sealed class DocumentBytesV7
    {
        /// <summary>
        /// Null if the document is complete, but larger than this version of LiteDB can store
        /// </summary>
        public byte[] Data { get; set; }

        /// <summary>
        /// Length that the document itself names
        /// </summary>
        public int Length { get; set; }

        /// <summary>
        /// Damage that did not keep the document from being read
        /// </summary>
        public List<string> Warnings { get; } = new List<string>();

        /// <summary>
        /// Something about the extend pages is wrong, so only the right _id proves that this is the right document
        /// </summary>
        public bool IsDoubtful { get; set; }

        /// <summary>
        /// Extend pages of the document that do not name the page before them
        /// </summary>
        public List<uint> JoinedPages { get; } = new List<uint>();
    }

    /// <summary>
    /// Reads the bytes of single documents of a v7 datafile. Throws if a document is not complete.
    /// </summary>
    internal sealed class DataReaderV7
    {
        private readonly PageReaderV7 _reader;

        // extend pages that follow a page they do not name: page => the page before it. Each has one place only.
        private readonly Dictionary<uint, uint> _joined = new Dictionary<uint, uint>();

        // extend pages that data blocks name, and those that more than one block names
        private HashSet<uint> _starts;
        private HashSet<uint> _shared;

        // extend pages without a page before them
        private List<uint> _firstPages;

        // extend page => the page before it, or 0 if several pages name it
        private Dictionary<uint, uint> _previous;

        // extend page => the page that names it as the page before it, or 0 if there are several
        private Dictionary<uint, uint> _followers;
        private bool _allBlocksRead;

        public DataReaderV7(PageReaderV7 reader)
        {
            _reader = reader;
        }

        /// <summary>
        /// Get the bytes of a document from its data block or from its chain of extend pages
        /// </summary>
        public DocumentBytesV7 Read(DataBlockV7 block)
        {
            var result = new DocumentBytesV7();

            if (block.IsExtended)
            {
                try
                {
                    this.ReadExtendData(block, result);
                }
                catch (LiteException)
                {
                    result = this.ReadCountedData(block.ExtendPageID);

                    if (result == null) throw;
                }

                if (result.Warnings.Count > 0) result = this.ReadCountedData(block.ExtendPageID) ?? result;
            }
            else
            {
                result.Data = block.Data;
                result.Length = block.Data.Length < 4 ? 0 : BitConverter.ToInt32(block.Data, 0);
            }

            if (result.Data == null)
            {
                // v4 cannot delete a damaged document, so the user has no way to make the file smaller
                if (result.Warnings.Count > 0) throw PageV7.Damaged($"it has {result.Length} bytes, which is over the limit of this version, and {string.Join(", ", result.Warnings)}");

                return result;
            }

            if (result.Data.Length < 5) throw PageV7.Damaged($"it has only {result.Data.Length} bytes");
            if (result.Length > result.Data.Length) throw PageV7.Damaged($"it has {result.Data.Length} of {result.Length} bytes");

            if (result.Length < result.Data.Length)
            {
                result.Warnings.Add($"it is followed by {result.Data.Length - result.Length} unexpected bytes");
            }

            return result;
        }

        /// <summary>
        /// The bytes are exactly one document
        /// </summary>
        public static bool IsDocument(byte[] bytes)
        {
            try
            {
                // the size of the result can differ: one of two fields whose names differ only in case is left out
                using (var reader = new BufferReader(bytes, true) { AllowDeeperNesting = true })
                {
                    return BitConverter.ToInt32(bytes, 0) == bytes.Length && reader.ReadDocument().GetValue() != null && reader.Position == bytes.Length;
                }
            }
            catch (Exception ex) when (ex is OutOfMemoryException == false)
            {
                return false;
            }
        }

        /// <summary>
        /// The length at the start of a document can be damaged. If nothing else is, the extend pages tell the right one.
        /// Returns null if they are not intact, or if they agree with the document.
        /// </summary>
        private DocumentBytesV7 ReadCountedData(uint pageID)
        {
            var previous = uint.MaxValue;

            using (var buffer = new MemoryStream())
            {
                while (pageID != uint.MaxValue)
                {
                    var page = _reader.ReadPage(pageID, PageV7.TYPE_EXTEND, out _);

                    // all pages but the last are full
                    if (page == null || page.IsMisnamed || page.PrevPageID != previous || buffer.Length % PageV7.EXTEND_DATA_SIZE != 0) return null;
                    if (page.ItemCount == 0 || page.ItemCount > PageV7.EXTEND_DATA_SIZE || buffer.Length > MAX_DOCUMENT_SIZE) return null;

                    buffer.Write(page.Data, 0, page.ItemCount);
                    previous = pageID;
                    pageID = page.NextPageID;
                }

                var data = buffer.ToArray();

                if (data.Length < 5 || data.Length > MAX_DOCUMENT_SIZE) return null;

                var named = BitConverter.ToInt32(data, 0);

                if (named == data.Length) return null;

                BitConverter.GetBytes(data.Length).CopyTo(data, 0);

                if (IsDocument(data) == false) return null;

                var result = new DocumentBytesV7 { Data = data, Length = data.Length };

                result.Warnings.Add($"it names {named} instead of {data.Length} bytes as its length");

                return result;
            }
        }

        /// <summary>
        /// Read the chain of extend pages of a document. The length at the start of the document limits the chain.
        /// </summary>
        private void ReadExtendData(DataBlockV7 block, DocumentBytesV7 result)
        {
            var pageID = block.ExtendPageID;
            var visited = new HashSet<uint>();
            var previous = uint.MaxValue;
            var read = 0L;

            using (var buffer = new MemoryStream())
            {
                while (true)
                {
                    if (visited.Add(pageID) == false) throw PageV7.Damaged($"extend page {previous} links back to page {pageID}");

                    var page = _reader.ReadExtendPage(pageID, previous, previous == uint.MaxValue ? -1 : result.Length - read, out var error) ?? throw PageV7.Damaged(error);

                    if (page.Damage != null) throw PageV7.Damaged($"extend page {pageID} is damaged: {page.Damage}");

                    var hasBackLink = page.PrevPageID == previous;

                    if (hasBackLink == false) this.CheckBackLink(page, previous, result);
                    if (page.IsMisnamed) result.IsDoubtful = true;

                    if (previous == uint.MaxValue)
                    {
                        result.Length = BitConverter.ToInt32(page.Data, 0);

                        if (result.Length < 5) throw PageV7.Damaged($"extend page {pageID} does not start with a valid length");
                    }

                    if (hasBackLink == false && this.HasEnd(page, result.Length - read) == false)
                    {
                        throw PageV7.Damaged($"extend page {pageID} has no right link to the pages before and behind it, so it can belong to another document");
                    }

                    var count = GetCount(page, previous, result.Length - read, result);

                    // a document over the limit is only checked: it cannot be stored, so it needs no memory
                    if (result.Length <= MAX_DOCUMENT_SIZE) buffer.Write(page.Data, 0, count);

                    read += count;

                    if (read >= result.Length)
                    {
                        if (page.NextPageID != uint.MaxValue)
                        {
                            result.Warnings.Add($"its last extend page {pageID} links to page {page.NextPageID}");
                        }

                        if (result.Length <= MAX_DOCUMENT_SIZE) result.Data = buffer.ToArray();

                        return;
                    }

                    if (count != PageV7.EXTEND_DATA_SIZE) throw PageV7.Damaged($"extend page {pageID} is not full, but {result.Length - read} bytes are missing");

                    var next = this.GetNext(page, result);

                    if (next == uint.MaxValue) throw PageV7.Damaged($"the chain of extend pages ends at page {pageID}, but {result.Length - read} bytes are missing");

                    previous = pageID;
                    pageID = next;
                }
            }
        }

        /// <summary>
        /// What follows this page is right: the next page names it, or it has the last bytes of the document
        /// </summary>
        private bool HasEnd(PageV7 page, long missing) => missing > PageV7.EXTEND_DATA_SIZE ?
            page.NextPageID != uint.MaxValue && _reader.ReadPage(page.NextPageID, PageV7.TYPE_EXTEND, out _)?.PrevPageID == page.PageID :
            page.NextPageID == uint.MaxValue && page.ItemCount == missing;

        /// <summary>
        /// Get the page behind an extend page. If its link is damaged, the only page that names this one as the page before it,
        /// and that no other page or data block leads to, is the right one.
        /// </summary>
        private uint GetNext(PageV7 page, DocumentBytesV7 result)
        {
            var next = page.NextPageID == uint.MaxValue ? null : _reader.ReadPage(page.NextPageID, PageV7.TYPE_EXTEND, out _);

            if ((next != null && next.PrevPageID == page.PageID) || page.IsMisnamed) return page.NextPageID;

            this.LoadStarts();

            if (_followers.TryGetValue(page.PageID, out var follower) == false || follower == 0) return page.NextPageID;
            if (_starts.Contains(follower) || _previous.ContainsKey(follower)) return page.NextPageID;

            result.IsDoubtful = true;
            result.Warnings.Add($"its extend page {page.PageID} has a wrong link to page {page.NextPageID} instead of {follower}");

            return follower;
        }

        /// <summary>
        /// Get the number of bytes in an extend page. All pages but the last are full, and the document names its length, so a
        /// damaged number loses nothing.
        /// </summary>
        private static int GetCount(PageV7 page, uint previous, long missing, DocumentBytesV7 result)
        {
            var isLast = page.NextPageID == uint.MaxValue;
            var expected = (int)Math.Min(missing, PageV7.EXTEND_DATA_SIZE);

            // more than the document needs is no damage of the number: v4 has the length of the document
            if (page.ItemCount == expected) return expected;

            var isRight = page.IsMisnamed == false && page.PrevPageID == previous &&
                isLast == (missing <= PageV7.EXTEND_DATA_SIZE) && page.Data.Skip(expected).All(x => x == 0);

            if (isRight == false) return Math.Min(page.ItemCount, page.Data.Length);

            result.Warnings.Add($"its extend page {page.PageID} counts {page.ItemCount} instead of {expected} bytes");

            return expected;
        }

        /// <summary>
        /// An extend page names another page than the one that led to it. Either the link to this page is wrong, and
        /// the page belongs to another document, or only its back link is damaged.
        /// </summary>
        private void CheckBackLink(PageV7 page, uint previous, DocumentBytesV7 result)
        {
            var named = page.PrevPageID;

            if (page.IsMisnamed) throw PageV7.Damaged($"extend page {page.PageID} has a damaged header");

            if (named == uint.MaxValue)
            {
                this.LoadStarts();

                if (_starts.Contains(page.PageID) || _allBlocksRead == false)
                {
                    throw PageV7.Damaged($"extend page {page.PageID} is the start of another document");
                }
            }
            else
            {
                var other = _reader.ReadPage(named, out _);

                if (other?.PageType == PageV7.TYPE_EXTEND && other.NextPageID == page.PageID)
                {
                    throw PageV7.Damaged($"extend page {page.PageID} belongs to the chain of page {named}, unless the link of that page is the wrong one");
                }

                if (other != null && this.CanPrecede(other))
                {
                    throw PageV7.Damaged($"extend page {page.PageID} seems to belong to the chain of the damaged page {named}");
                }
            }

            this.LoadStarts();

            // the link to this page is as good as that of another page or data block
            if ((previous == uint.MaxValue ? _shared : _starts).Contains(page.PageID))
            {
                throw PageV7.Damaged($"extend page {page.PageID} is the start of another document");
            }

            if (_previous.TryGetValue(page.PageID, out var first) && first != previous)
            {
                throw PageV7.Damaged($"several extend pages link to page {page.PageID}");
            }

            if (_joined.TryGetValue(page.PageID, out var known) == false)
            {
                _joined[page.PageID] = previous;
            }
            else if (known != previous)
            {
                throw PageV7.Damaged($"several documents lead to extend page {page.PageID}");
            }

            result.IsDoubtful = true;
            result.JoinedPages.Add(page.PageID);
            result.Warnings.Add($"its extend page {page.PageID} has a wrong back link to page {named}");
        }

        /// <summary>
        /// The page lost its link to the next page, so it can be the one before any extend page
        /// </summary>
        private bool CanPrecede(PageV7 page)
        {
            // these pages are never extend pages
            if (page.PageID < 2) return false;
            if (page.IsMisnamed || page.Damage != null) return true;

            // an empty page of v4, and not an extend page whose type is damaged
            if (page.PageType == 0 && page.ItemCount == 0) return false;
            if (page.PageType != PageV7.TYPE_EXTEND) return page.PageType < PageV7.TYPE_COLLECTION || page.PageType > PageV7.TYPE_EXTEND;

            // the last page of a chain, or a page that both sides connect with another one
            return page.NextPageID == uint.MaxValue ?
                page.ItemCount == PageV7.EXTEND_DATA_SIZE :
                _reader.ReadPage(page.NextPageID, PageV7.TYPE_EXTEND, out _)?.PrevPageID != page.PageID;
        }

        /// <summary>
        /// Another data block names, or could name, the same extend pages, so the block can lead to a wrong document.
        /// Needed only for doubtful documents: the first call reads all data pages.
        /// </summary>
        /// <param name="block">Block with extend pages</param>
        /// <param name="certain">Say no only if no data page is damaged</param>
        public bool IsShared(DataBlockV7 block, bool certain)
        {
            if (block.IsExtended == false) return false;

            this.LoadStarts();

            return _shared.Contains(block.ExtendPageID) || (certain && _allBlocksRead == false);
        }

        /// <summary>
        /// Get the first extend pages that no data block names. Returns nothing if a damaged page can have such a block.
        /// </summary>
        public IEnumerable<uint> GetLostStarts()
        {
            this.LoadStarts();

            return _allBlocksRead ? _firstPages.Where(x => _starts.Contains(x) == false) : Enumerable.Empty<uint>();
        }

        private void LoadStarts()
        {
            if (_starts != null) return;

            _starts = new HashSet<uint>();
            _shared = new HashSet<uint>();
            _firstPages = new List<uint>();
            _previous = new Dictionary<uint, uint>();
            _followers = new Dictionary<uint, uint>();
            _allBlocksRead = _reader.FilePages >= _reader.ExpectedPages;

            // page 1 is reserved for the file locks of v4
            for (uint pageID = 2; pageID < _reader.UsedPages; pageID++)
            {
                var page = _reader.ReadPage(pageID, out _);

                if (page.Damage != null || page.IsMisnamed || page.PageType > PageV7.TYPE_EXTEND) _allBlocksRead = false;

                if (page.PageType == PageV7.TYPE_EXTEND && page.NextPageID != uint.MaxValue)
                {
                    _previous[page.NextPageID] = _previous.ContainsKey(page.NextPageID) ? 0 : pageID;
                }

                if (page.PageType == PageV7.TYPE_EXTEND && page.PrevPageID == uint.MaxValue) _firstPages.Add(pageID);

                if (page.PageType == PageV7.TYPE_EXTEND && page.PrevPageID != uint.MaxValue && page.IsMisnamed == false)
                {
                    _followers[page.PrevPageID] = _followers.ContainsKey(page.PrevPageID) ? 0 : pageID;
                }

                foreach (var other in page.Blocks.Where(x => x.IsExtended))
                {
                    if (_starts.Add(other.ExtendPageID) == false) _shared.Add(other.ExtendPageID);
                }
            }
        }
    }
}
