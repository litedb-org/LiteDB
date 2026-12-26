using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads and decrypts single pages of a v7 datafile. I/O errors are thrown; damaged pages are returned as errors.
    /// </summary>
    internal sealed class PageReaderV7 : IDisposable
    {
        private readonly Stream _stream;
        private readonly AesEncryption _aes;
        private readonly long _filePages;

        // original content of pages that an interrupted v4 write may have left half written: pageID => stream page
        private readonly Dictionary<uint, long> _journal;

        private readonly HashSet<uint> _misnamed = new HashSet<uint>();

        // what was found out about pages that do not follow the rules of v4
        private readonly Dictionary<uint, PageRepairV7> _repairs = new Dictionary<uint, PageRepairV7>();
        private readonly HashSet<uint> _checked = new HashSet<uint>();
        private readonly Dictionary<uint, bool> _isExtendStart = new Dictionary<uint, bool>();
        private readonly Dictionary<uint, KeyValuePair<int, int>> _lastNodes = new Dictionary<uint, KeyValuePair<int, int>>();
        private readonly PagePlacesV7 _places;

        private PageV7 _last;

        /// <summary>
        /// Called once for each page whose header does not name its position
        /// </summary>
        public Action<PageV7> OnMisnamed { get; set; }

        /// <summary>
        /// Called once for each page that was repaired, with a message
        /// </summary>
        public Action<PageV7, string> OnRepaired { get; set; }

        /// <summary>
        /// A page behind the last page of the database was asked for, so that number can be damaged
        /// </summary>
        public bool IsEndExceeded { get; private set; }

        public PageV7 Header { get; private set; }

        /// <summary>
        /// The page type in the file for the header page. Any other type than that of a header is damaged.
        /// </summary>
        public byte HeaderType { get; private set; }

        /// <summary>
        /// The file is not encrypted, but the header has a part of what an encrypted file needs
        /// </summary>
        public bool IsSaltDamaged { get; }

        /// <summary>
        /// Pages that were read from another place, because their headers tell where they belong
        /// </summary>
        public IEnumerable<KeyValuePair<uint, uint>> MovedPages => _places.Moved;

        /// <summary>
        /// Number of pages in the file or in the header, whichever is higher
        /// </summary>
        public long MaxPages => Math.Max(this.ExpectedPages, _filePages);

        public PageReaderV7(Stream stream, string password)
        {
            _stream = stream;
            _filePages = stream.Length / PageV7.PAGE_SIZE;

            _places = new PagePlacesV7(this);

            this.Header = ReadHeader(this.ReadBuffer(0));

            // an encrypted file has both, so one of them alone is damaged
            var isEncrypted = this.Header.Salt.IsFullZero() == false && this.Header.Password.IsFullZero() == false;

            this.IsSaltDamaged = isEncrypted == false && this.Header.Salt.IsFullZero() != this.Header.Password.IsFullZero();

            if (password == null && isEncrypted)
            {
                throw LiteException.InvalidPassword();
            }
            else if (password != null)
            {
                if (isEncrypted == false)
                {
                    throw LiteException.FileNotEncrypted();
                }

                if (AesEncryption.HashSHA1(password).SequenceEqual(this.Header.Password) == false)
                {
                    throw LiteException.InvalidPassword();
                }

                _aes = new AesEncryption(password, this.Header.Salt);
            }

            try
            {
                var journal = new JournalV7(this.Header, _filePages, this.ReadBuffer, this.ReadContent);

                this.IsInterrupted = journal.IsInterrupted;
                this.JournalProblems = journal.Problems;
                _journal = journal.Pages;

                if (_journal.TryGetValue(0, out var header)) this.Header = ReadHeader(this.ReadBuffer(header));
            }
            catch
            {
                _aes?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Number of pages the database should have. The file can be shorter when it was truncated.
        /// </summary>
        public long ExpectedPages => (long)this.Header.LastPageID + 1;

        public long FilePages => _filePages;

        /// <summary>
        /// A v4 write did not finish, and the original pages follow the last page
        /// </summary>
        public bool IsInterrupted { get; }

        /// <summary>
        /// What makes the copies of these original pages doubtful
        /// </summary>
        public List<string> JournalProblems { get; }

        /// <summary>
        /// Number of pages that belong to the database and exist in the file
        /// </summary>
        public long UsedPages => Math.Min(this.FilePages, this.ExpectedPages);

        /// <summary>
        /// Read a page. Returns null, and the reason in error, when there is no such page in the file.
        /// </summary>
        public PageV7 ReadPage(uint pageID, out string error)
        {
            error = null;

            if (_last != null && _last.PageID == pageID) return _last;

            var buffer = this.ReadContent(pageID) ?? _places.FindMissing(pageID);

            if (buffer == null)
            {
                error = $"page {pageID} is past the end of the file ({_filePages} pages)";
                return null;
            }

            if (pageID >= this.ExpectedPages) this.IsEndExceeded = true;

            return _last = pageID == 0 ? new PageV7(pageID, buffer) : this.CreatePage(pageID, buffer);
        }

        /// <summary>
        /// Get the decrypted bytes of a page, or null if it is not in the file
        /// </summary>
        public byte[] ReadContent(uint pageID)
        {
            var position = (long)pageID;
            var inJournal = _journal != null && _journal.TryGetValue(pageID, out position);

            // v4 writes its journal without encryption
            return inJournal ? this.ReadBuffer(position) : this.ReadPlace(pageID);
        }

        /// <summary>
        /// Get the decrypted bytes at a place of the file, also if there is a copy of the page from before an unfinished write
        /// </summary>
        public byte[] ReadPlace(uint pageID)
        {
            if (pageID >= _filePages) return null;

            var buffer = this.ReadBuffer(pageID);

            // the header is never encrypted
            if (_aes == null || pageID == 0) return buffer;

            // v3 leaves pages empty that it did not get to write, and that is not encrypted
            return buffer.IsFullZero() ? buffer : _aes.Decrypt(buffer);
        }

        /// <summary>
        /// Create a page from its bytes. Repair what the rest of the file proves to be damaged.
        /// </summary>
        private PageV7 CreatePage(uint pageID, byte[] buffer)
        {
            var isAmbiguous = false;

            // the pages behind the end are old copies
            if (BitConverter.ToUInt32(buffer, 0) != pageID && pageID < this.UsedPages)
            {
                buffer = _places.Find(pageID, buffer, out isAmbiguous);
            }

            if (buffer[4] == PageV7.TYPE_INDEX) IndexPageRepairV7.UseRealLengths(buffer, this.MaxPages);

            var isNew = _checked.Add(pageID);

            if (isNew)
            {
                var found = PageRepairV7.FindStart(buffer, pageID, this.MaxPages, this.IsExtendStart, this.ReadContent) ?? PageRepairV7.Find(buffer, this.MaxPages);

                if (found != null) _repairs[pageID] = found;
            }

            if (_repairs.TryGetValue(pageID, out var repair) == false) return new PageV7(pageID, buffer, null, isAmbiguous, this.IsExtendStart, this.FindLastNodes);

            repair.Apply(buffer);

            var page = new PageV7(pageID, buffer, repair, isAmbiguous, this.IsExtendStart, this.FindLastNodes);

            if (isNew && pageID < this.ExpectedPages && repair.Items < 0) this.OnRepaired?.Invoke(page, $"Page {pageID} was repaired: {repair.Message}");

            return page;
        }

        /// <summary>
        /// A document can start at this page. Reads only the page header, because this is asked while another page is created.
        /// </summary>
        private bool IsExtendStart(uint pageID)
        {
            if (pageID < 2 || pageID >= this.UsedPages) return false;
            if (_isExtendStart.TryGetValue(pageID, out var result)) return result;

            var buffer = this.ReadContent(pageID);

            result = buffer[4] == PageV7.TYPE_EXTEND && BitConverter.ToUInt32(buffer, 0) == pageID && BitConverter.ToUInt32(buffer, 5) == uint.MaxValue;

            return _isExtendStart[pageID] = result;
        }

        /// <summary>
        /// Get position and number of the index entries behind the damaged part of a page. The position is -1 if there are none. Many
        /// links can lead to the page, and each reads it again.
        /// </summary>
        private KeyValuePair<int, int> FindLastNodes(uint pageID, byte[] buffer)
        {
            if (_lastNodes.TryGetValue(pageID, out var result)) return result;

            var position = new IndexPageRepairV7(buffer, PageRepairV7.GetEnd(buffer), this.MaxPages, pageID, this.ReadContent).FindLast(out var count);

            return _lastNodes[pageID] = new KeyValuePair<int, int>(position, count);
        }

        /// <summary>
        /// Read a page that must have the given type. Returns null, and the reason in error, when it has not.
        /// </summary>
        public PageV7 ReadPage(uint pageID, byte pageType, out string error)
        {
            var page = this.ReadPage(pageID, out error);

            if (page == null) return null;

            if (page.PageType == pageType)
            {
                if (page.IsMisnamed && _misnamed.Add(pageID)) this.OnMisnamed?.Invoke(page);

                return page;
            }

            error = _places.IsLost(pageID) ? $"the content of page {pageID} is lost" : $"page {pageID} has type {page.PageType} instead of {pageType}";
            return null;
        }

        /// <summary>
        /// Read an extend page. If only its type is damaged, everything else follows from the page before it and from the number of
        /// bytes that are missing.
        /// </summary>
        /// <param name="pageID">Page to read</param>
        /// <param name="previous">Page that leads to it</param>
        /// <param name="missing">Bytes from this page to the end of the document, or -1 for its first page, which has this number</param>
        /// <param name="error">Reason if the result is null</param>
        public PageV7 ReadExtendPage(uint pageID, uint previous, long missing, out string error)
        {
            var page = this.ReadPage(pageID, PageV7.TYPE_EXTEND, out error);

            if (page != null || pageID < 2 || pageID >= this.UsedPages) return page;

            var buffer = this.ReadContent(pageID);
            var type = buffer[4];

            buffer[4] = PageV7.TYPE_EXTEND;

            if (BitConverter.ToUInt32(buffer, 0) != pageID || PageRepairV7.IsIntact(buffer, this.MaxPages) == false) return null;

            page = new PageV7(pageID, buffer);

            if (missing < 0) missing = BitConverter.ToInt32(page.Data, 0);

            if (page.PrevPageID != previous || page.ItemCount != Math.Min(missing, PageV7.EXTEND_DATA_SIZE)) return null;
            if ((page.NextPageID == uint.MaxValue) != (missing <= PageV7.EXTEND_DATA_SIZE)) return null;

            _repairs[pageID] = PageRepairV7.Type(type, PageV7.TYPE_EXTEND);
            _last = null;
            this.OnRepaired?.Invoke(page, $"Page {pageID} was repaired: {_repairs[pageID].Message}");

            return this.ReadPage(pageID, PageV7.TYPE_EXTEND, out error);
        }

        private PageV7 ReadHeader(byte[] buffer)
        {
            if (FileReaderV7.IsVersion(buffer) == false) throw LiteException.InvalidDatabase();

            this.HeaderType = buffer[4];

            // the text and the version behind it prove that this is the header
            buffer[4] = PageV7.TYPE_HEADER;

            return new PageV7(0, buffer);
        }

        private byte[] ReadBuffer(long position)
        {
            var buffer = new byte[PageV7.PAGE_SIZE];

            try
            {
                _stream.Position = position * PageV7.PAGE_SIZE;
                _stream.ReadRequired(buffer, 0, PageV7.PAGE_SIZE);
            }
            catch (Exception ex) when (ex is IOException == false)
            {
                // a caller must be able to tell a failed read from a damaged page
                throw new IOException(ex.Message, ex);
            }

            return buffer;
        }

        public void Dispose()
        {
            _aes?.Dispose();
            _stream.Dispose();
        }
    }
}
