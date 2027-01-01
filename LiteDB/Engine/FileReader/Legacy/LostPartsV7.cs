using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Finds the items behind the damaged part of a page. Many links can lead to such a page, and each reads it again, so the
    /// positions are kept.
    /// </summary>
    internal sealed class LostPartsV7
    {
        private readonly Dictionary<uint, bool> _isExtendStart = new Dictionary<uint, bool>();
        private readonly Dictionary<uint, KeyValuePair<int, int>> _lastNodes = new Dictionary<uint, KeyValuePair<int, int>>();
        private readonly Dictionary<uint, KeyValuePair<int, int>> _lastIndexes = new Dictionary<uint, KeyValuePair<int, int>>();
        private readonly Dictionary<uint, ushort[]> _lastBlocks = new Dictionary<uint, ushort[]>();
        private readonly Dictionary<uint, bool> _isData = new Dictionary<uint, bool>();
        private readonly PageReaderV7 _reader;

        public LostPartsV7(PageReaderV7 reader)
        {
            _reader = reader;
        }

        /// <summary>
        /// A document can start at this page. Reads only the page header, because this is asked while another page is created.
        /// </summary>
        public bool IsExtendStart(uint pageID)
        {
            if (pageID < 2 || pageID >= _reader.UsedPages) return false;
            if (_isExtendStart.TryGetValue(pageID, out var result)) return result;

            var buffer = _reader.ReadContent(pageID);

            result = buffer[4] == PageV7.TYPE_EXTEND && BitConverter.ToUInt32(buffer, 0) == pageID && BitConverter.ToUInt32(buffer, 5) == uint.MaxValue;

            return _isExtendStart[pageID] = result;
        }

        /// <summary>
        /// The position of a page in the file had 32 bits in old versions, so they ignored the upper 12 bits of its number. Returns the
        /// data page without them if a link leads behind the end of the file. The caller must still compare the document
        /// with the key.
        /// </summary>
        public AddressV7 FindBlock(AddressV7 link)
        {
            var pageID = link.PageID & 0xFFFFF;

            if (link.IsEmpty || link.PageID < _reader.MaxPages || pageID < 2 || pageID >= _reader.UsedPages) return link;

            if (_isData.TryGetValue(pageID, out var isData) == false)
            {
                var buffer = _reader.ReadContent(pageID);

                _isData[pageID] = isData = buffer[4] == PageV7.TYPE_DATA && BitConverter.ToUInt32(buffer, 0) == pageID;
            }

            return isData ? new AddressV7(pageID, link.Index) : link;
        }

        /// <summary>
        /// Position and number of the last entries of an index page. The position is -1 if there are none.
        /// </summary>
        public KeyValuePair<int, int> FindNodes(uint pageID, byte[] buffer)
        {
            if (_lastNodes.TryGetValue(pageID, out var result)) return result;

            var position = new IndexPageRepairV7(buffer, PageRepairV7.GetEnd(buffer), _reader.MaxPages, pageID, _reader.ReadContent).FindLast(out var count);

            return _lastNodes[pageID] = new KeyValuePair<int, int>(position, count);
        }

        /// <summary>
        /// Position and slot of the first intact index of a collection page. The position is -1 if there is none.
        /// </summary>
        public KeyValuePair<int, int> FindIndexes(uint pageID, byte[] buffer)
        {
            if (_lastIndexes.TryGetValue(pageID, out var result)) return result;

            return _lastIndexes[pageID] = FindIndexes(buffer);
        }

        public static KeyValuePair<int, int> FindIndexes(byte[] buffer)
        {
            var position = new CollectionPageRepairV7(buffer).FindIndexes(out var slot, isCollection: true);

            return new KeyValuePair<int, int>(position, slot);
        }

        /// <summary>
        /// Positions of the last blocks of a data page
        /// </summary>
        public ushort[] FindBlocks(uint pageID, byte[] buffer)
        {
            if (_lastBlocks.TryGetValue(pageID, out var result)) return result;

            return _lastBlocks[pageID] = PageRepairV7.FindLastBlocks(buffer, this.IsExtendStart).Select(x => (ushort)x).ToArray();
        }
    }
}
