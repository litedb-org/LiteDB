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
        // v4 sets the last byte of the header while it overwrites pages in place
        private const int RECOVERY_FLAG_POSITION = PageV7.PAGE_SIZE - 1;

        private readonly Stream _stream;
        private readonly AesEncryption _aes;
        private readonly long _filePages;

        // original content of pages that an interrupted v4 write may have left half written: pageID => stream page
        private readonly Dictionary<uint, long> _journal = new Dictionary<uint, long>();

        private readonly HashSet<uint> _misnamed = new HashSet<uint>();

        // what was found out about pages that do not follow the rules of v4
        private readonly Dictionary<uint, PageRepairV7> _repairs = new Dictionary<uint, PageRepairV7>();
        private readonly HashSet<uint> _checked = new HashSet<uint>();
        private readonly HashSet<uint> _misplaced = new HashSet<uint>();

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

        public PageReaderV7(Stream stream, string password)
        {
            _stream = stream;
            _filePages = stream.Length / PageV7.PAGE_SIZE;

            this.Header = ReadHeader(this.ReadBuffer(0));

            if (password == null && !this.Header.Salt.IsFullZero())
            {
                throw LiteException.InvalidPassword();
            }
            else if (password != null)
            {
                if (this.Header.Salt.IsFullZero())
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
                this.LoadJournal();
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
        public bool IsInterrupted { get; private set; }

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

            var buffer = this.ReadContent(pageID);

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
        private byte[] ReadContent(uint pageID)
        {
            var inJournal = _journal.TryGetValue(pageID, out var position);

            if (inJournal == false) position = pageID;
            if (position >= _filePages) return null;

            var buffer = this.ReadBuffer(position);

            // v4 writes its journal without encryption, and the header is never encrypted
            if (_aes == null || pageID == 0 || inJournal) return buffer;

            // v3 leaves pages empty that it did not get to write, and that is not encrypted
            return buffer.IsFullZero() ? buffer : _aes.Decrypt(buffer);
        }

        /// <summary>
        /// Create a page from its bytes. Repair what the rest of the file proves to be damaged.
        /// </summary>
        private PageV7 CreatePage(uint pageID, byte[] buffer)
        {
            var named = BitConverter.ToUInt32(buffer, 0);

            var isAmbiguous = false;

            // the pages behind the end are old copies
            if (named != pageID && named > 1 && named < this.UsedPages && pageID < this.UsedPages)
            {
                buffer = this.FindMisplaced(pageID, named, buffer, out isAmbiguous);
            }

            var isNew = _checked.Add(pageID);

            if (isNew)
            {
                var found = PageRepairV7.Find(buffer, Math.Max(this.ExpectedPages, _filePages));

                if (found != null) _repairs[pageID] = found;
            }

            if (_repairs.TryGetValue(pageID, out var repair) == false) return new PageV7(pageID, buffer, null, isAmbiguous);

            repair.Apply(buffer);

            var page = new PageV7(pageID, buffer, repair, isAmbiguous);

            if (isNew && pageID < this.ExpectedPages && repair.Items < 0) this.OnRepaired?.Invoke(page, $"Page {pageID} was repaired: {repair.Message}");

            return page;
        }

        /// <summary>
        /// Get the content of a page that names the place of another page
        /// </summary>
        private byte[] FindMisplaced(uint pageID, uint named, byte[] buffer, out bool isAmbiguous)
        {
            var other = this.ReadContent(named);
            var isKnown = _misplaced.Add(pageID) == false;

            isAmbiguous = false;

            // Each of two pages names the place of the other one: they were written to the wrong places
            if (BitConverter.ToUInt32(other, 0) == pageID)
            {
                if (isKnown == false && _misplaced.Contains(named) == false)
                {
                    this.OnRepaired?.Invoke(new PageV7(pageID, other), $"Pages {pageID} and {named} were exchanged, as both page headers tell. Each was read from the place of the other");
                }

                return other;
            }

            if (BitConverter.ToUInt32(other, 0) != named || other[4] != buffer[4]) return buffer;

            if (other.SequenceEqual(buffer))
            {
                if (isKnown == false) this.OnRepaired?.Invoke(new PageV7(named, other), $"Page {pageID} has the content of page {named}, so its own content is lost");

                // an empty page
                return new byte[PageV7.PAGE_SIZE];
            }

            // only the page id is wrong, or this is an old copy of the other page
            isAmbiguous = true;

            return buffer;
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

            error = $"page {pageID} has type {page.PageType} instead of {pageType}";
            return null;
        }

        private PageV7 ReadHeader(byte[] buffer)
        {
            if (FileReaderV7.IsVersion(buffer) == false) throw LiteException.InvalidDatabase();

            this.HeaderType = buffer[4];

            // the text and the version behind it prove that this is the header
            buffer[4] = PageV7.TYPE_HEADER;

            return new PageV7(0, buffer);
        }

        /// <summary>
        /// v4 copies the original pages behind the last page before it overwrites them, and restores them on the
        /// next open if the header has the recovery flag. Read those copies instead of the unfinished pages.
        /// Without the flag v4 ignores the copies: the write was finished, or did not get to the header.
        /// </summary>
        private void LoadJournal()
        {
            if (this.ReadBuffer(0)[RECOVERY_FLAG_POSITION] == 0) return;

            this.IsInterrupted = true;

            for (var position = this.ExpectedPages; position < _filePages; position++)
            {
                var buffer = this.ReadBuffer(position);
                var pageID = BitConverter.ToUInt32(buffer, 0);

                if (pageID == 0)
                {
                    // only a real header can replace the header
                    if (buffer[4] != PageV7.TYPE_HEADER || FileReaderV7.IsVersion(buffer) == false) continue;

                    _journal[pageID] = position;
                }
                else if (pageID < position)
                {
                    _journal[pageID] = position;
                }
            }

            if (_journal.TryGetValue(0, out var header))
            {
                this.Header = ReadHeader(this.ReadBuffer(header));
            }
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
