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

        private PageV7 _last;

        public PageV7 Header { get; private set; }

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

            this.LoadJournal();
        }

        /// <summary>
        /// Number of pages the database should have. The file can be shorter when it was truncated.
        /// </summary>
        public long ExpectedPages => (long)this.Header.LastPageID + 1;

        public long FilePages => _filePages;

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

            var inJournal = _journal.TryGetValue(pageID, out var position);

            if (inJournal == false) position = pageID;

            if (position >= _filePages)
            {
                error = $"page {pageID} is past the end of the file ({_filePages} pages)";
                return null;
            }

            var buffer = this.ReadBuffer(position);

            // v4 writes its journal without encryption, and the header is never encrypted
            if (_aes != null && pageID > 0 && inJournal == false)
            {
                buffer = _aes.Decrypt(buffer);
            }

            var page = new PageV7(buffer);

            if (page.PageID != pageID)
            {
                error = $"page {pageID} is damaged: its header names page {page.PageID}";
                return null;
            }

            return _last = page;
        }

        /// <summary>
        /// Read a page that must have the given type. Returns null, and the reason in error, when it has not.
        /// </summary>
        public PageV7 ReadPage(uint pageID, byte pageType, out string error)
        {
            var page = this.ReadPage(pageID, out error);

            if (page == null || page.PageType == pageType) return page;

            error = $"page {pageID} has type {page.PageType} instead of {pageType}";
            return null;
        }

        private static PageV7 ReadHeader(byte[] buffer)
        {
            var header = new PageV7(buffer);

            if (header.PageType != PageV7.TYPE_HEADER || header.Salt == null) throw LiteException.InvalidDatabase();

            return header;
        }

        /// <summary>
        /// v4 copies the original pages behind the last page before it overwrites them, and restores them on the
        /// next open if the header still has the recovery flag. Read those copies instead of the unfinished pages.
        /// </summary>
        private void LoadJournal()
        {
            if (this.ReadBuffer(0)[RECOVERY_FLAG_POSITION] == 0) return;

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

            _stream.Position = position * PageV7.PAGE_SIZE;
            _stream.ReadRequired(buffer, 0, PageV7.PAGE_SIZE);

            return buffer;
        }

        public void Dispose()
        {
            _aes?.Dispose();
            _stream.Dispose();
        }
    }
}
