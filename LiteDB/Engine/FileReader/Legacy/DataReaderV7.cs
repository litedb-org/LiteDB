using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads the bytes of single documents of a v7 datafile. Throws if a document is not complete.
    /// </summary>
    internal sealed class DataReaderV7
    {
        private readonly PageReaderV7 _reader;

        private HashSet<uint> _shared;

        public DataReaderV7(PageReaderV7 reader)
        {
            _reader = reader;
        }

        /// <summary>
        /// Get the bytes of a document from its data block or from its chain of extend pages
        /// </summary>
        public byte[] Read(DataBlockV7 block, Action<string> warn)
        {
            var data = block.ExtendPageID == uint.MaxValue ? block.Data : this.ReadExtendData(block, warn);

            if (data.Length < 5) throw PageV7.Damaged($"it has only {data.Length} bytes");

            var length = BitConverter.ToInt32(data, 0);

            if (length > data.Length) throw PageV7.Damaged($"it has {data.Length} of {length} bytes");

            if (length < data.Length)
            {
                warn($"The document at {block.Position} was read, but it is followed by {data.Length - length} unexpected bytes");
            }

            return data;
        }

        /// <summary>
        /// Read the chain of extend pages of a document. The length at the start of the document limits the chain.
        /// </summary>
        private byte[] ReadExtendData(DataBlockV7 block, Action<string> warn)
        {
            var pageID = block.ExtendPageID;

            var visited = new HashSet<uint>();
            var previous = uint.MaxValue;
            var length = 0;

            using (var buffer = new MemoryStream())
            {
                while (true)
                {
                    if (visited.Add(pageID) == false) throw PageV7.Damaged($"extend page {previous} links back to page {pageID}");

                    var page = _reader.ReadPage(pageID, PageV7.TYPE_EXTEND, out var error) ?? throw PageV7.Damaged(error);

                    if (page.Damage != null) throw PageV7.Damaged($"extend page {pageID} is damaged: {page.Damage}");

                    if (page.PrevPageID != previous && this.IsLinked(page.PrevPageID, pageID))
                    {
                        throw PageV7.Damaged($"extend page {pageID} belongs to the chain of page {page.PrevPageID}");
                    }

                    buffer.Write(page.Data, 0, page.Data.Length);

                    if (previous == uint.MaxValue)
                    {
                        length = page.Data.Length < 4 ? 0 : BitConverter.ToInt32(page.Data, 0);

                        if (length < 5 || length > MAX_DOCUMENT_SIZE) throw PageV7.Damaged($"extend page {pageID} does not start with a valid length");
                    }

                    if (buffer.Length >= length)
                    {
                        if (page.NextPageID != uint.MaxValue)
                        {
                            warn($"The document at {block.Position} was read, but its last extend page {pageID} links to page {page.NextPageID}");
                        }

                        return buffer.ToArray();
                    }

                    if (page.Data.Length != PageV7.EXTEND_DATA_SIZE) throw PageV7.Damaged($"extend page {pageID} is not full, but {length - buffer.Length} bytes are missing");
                    if (page.NextPageID == uint.MaxValue) throw PageV7.Damaged($"the chain of extend pages ends at page {pageID}, but {length - buffer.Length} bytes are missing");

                    previous = pageID;
                    pageID = page.NextPageID;
                }
            }
        }

        private bool IsLinked(uint fromPageID, uint toPageID) =>
            fromPageID != uint.MaxValue && _reader.ReadPage(fromPageID, PageV7.TYPE_EXTEND, out _)?.NextPageID == toPageID;

        /// <summary>
        /// Another data block names the same extend pages, so at least one of them is wrong. Needed only for
        /// doubtful documents: the first call reads all data pages.
        /// </summary>
        public bool IsShared(DataBlockV7 block)
        {
            if (block.ExtendPageID == uint.MaxValue) return false;

            if (_shared == null)
            {
                var known = new HashSet<uint>();
                _shared = new HashSet<uint>();

                for (uint pageID = 1; pageID < _reader.UsedPages; pageID++)
                {
                    var page = _reader.ReadPage(pageID, PageV7.TYPE_DATA, out _);

                    if (page == null) continue;

                    foreach (var other in page.Blocks.Where(x => x.ExtendPageID != uint.MaxValue))
                    {
                        if (known.Add(other.ExtendPageID) == false) _shared.Add(other.ExtendPageID);
                    }
                }
            }

            return _shared.Contains(block.ExtendPageID);
        }
    }
}
