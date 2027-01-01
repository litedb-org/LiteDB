using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reads the entries of the indexes of a v7 datafile that have a document (the first and the last entry have none)
    /// </summary>
    internal sealed class IndexReaderV7
    {
        private readonly PageReaderV7 _reader;
        private readonly IndexMapV7 _indexes;

        public IndexReaderV7(PageReaderV7 reader, IndexMapV7 indexes)
        {
            _reader = reader;
            _indexes = indexes;
        }

        public IEnumerable<IndexNodeV7> ReadPrimary(string collection) => this.ReadNodes(_indexes.GetPrimaryPages(collection));

        public IEnumerable<IndexNodeV7> ReadSecondary(string collection) => this.ReadNodes(_indexes.GetSecondaryPages(collection));

        private IEnumerable<IndexNodeV7> ReadNodes(IEnumerable<uint> indexPages)
        {
            foreach (var pageID in indexPages)
            {
                var page = _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _);

                // the end of a document can prove later that this is an extend page with a damaged type
                if (page == null) continue;

                foreach (var node in page.Nodes)
                {
                    if (node.HasDocument) yield return node;
                }
            }
        }

        /// <summary>
        /// Read the same entries as ReadPrimary: first along the linked list of the index, which is the order v4 uses,
        /// then those that a damaged list does not reach.
        /// </summary>
        public IEnumerable<IndexNodeV7> ReadPrimaryInOrder(string collection)
        {
            var pages = _indexes.GetPrimaryPages(collection).ToList();
            var allowed = new HashSet<uint>(pages);
            var visited = new BlockSetV7();
            var address = _indexes.GetPrimaryHead(collection);
            PageV7 page = null;

            // a damaged list can have a loop or lead into another index
            while (allowed.Contains(address.PageID))
            {
                if (page?.PageID != address.PageID) page = _reader.ReadPage(address.PageID, PageV7.TYPE_INDEX, out _);

                var node = page?.FindNode(address.Index);

                if (node == null || visited.Add(address) == false) break;
                if (node.HasDocument) yield return node;

                address = node.Next[0];
            }

            foreach (var pageID in pages)
            {
                page = _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _);

                if (page == null) continue;

                foreach (var node in page.Nodes)
                {
                    // on a damaged page two entries can have the same address: only the first was visited
                    var done = visited.Contains(node.Position) && page.FindNode(node.Position.Index) == node;

                    if (done == false && node.HasDocument) yield return node;
                }
            }
        }
    }
}
