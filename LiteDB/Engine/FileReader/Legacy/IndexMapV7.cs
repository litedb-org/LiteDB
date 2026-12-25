using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Finds the pages of each index in a v7 datafile. An index page does not name its index, so a damaged link
    /// could lead into another collection. A link is therefore followed only if its target links back, and
    /// an index whose head and tail do not meet gets only pages that no intact index owns.
    /// </summary>
    internal sealed class IndexMapV7
    {
        private sealed class IndexPages
        {
            public string Collection;
            public CollectionIndexV7 Index;
            public bool Intact;
            public List<uint> Pages = new List<uint>();
            public List<uint> Unverified = new List<uint>();
        }

        private readonly PageReaderV7 _reader;
        private readonly Dictionary<string, PageV7> _collections;
        private readonly Action<string, uint, string> _report;
        private readonly HashSet<string> _reported = new HashSet<string>();
        private readonly bool _allCollectionsReadable;

        private readonly List<IndexPages> _primary = new List<IndexPages>();
        private List<IndexPages> _secondary;

        private readonly HashSet<uint> _owned = new HashSet<uint>();
        private readonly BlockSetV7 _referenced = new BlockSetV7();
        private readonly HashSet<AddressV7> _contested = new HashSet<AddressV7>();

        /// <param name="reader">Page source</param>
        /// <param name="collections">Readable collection pages by collection name</param>
        /// <param name="allCollectionsReadable">False if the pages of a lost collection may be without owner</param>
        /// <param name="report">Receives collection, page and message of each broken link in an _id index</param>
        public IndexMapV7(PageReaderV7 reader, Dictionary<string, PageV7> collections, bool allCollectionsReadable, Action<string, uint, string> report)
        {
            _reader = reader;
            _collections = collections;
            _allCollectionsReadable = allCollectionsReadable;
            _report = report;

            this.LoadPrimary();
        }

        /// <summary>
        /// Pages of the _id index of a collection
        /// </summary>
        public IEnumerable<uint> GetPrimaryPages(string collection) =>
            _primary.Where(x => x.Collection == collection).SelectMany(x => x.Pages);

        /// <summary>
        /// Pages of all other indexes of a collection. They lead to documents that the _id index lost.
        /// </summary>
        public IEnumerable<uint> GetSecondaryPages(string collection)
        {
            this.LoadSecondary();

            return _secondary.Where(x => x.Collection == collection).SelectMany(x => x.Pages);
        }

        /// <summary>
        /// An _id index has an entry for this data block
        /// </summary>
        public bool IsReferenced(AddressV7 block) => _referenced.Contains(block);

        /// <summary>
        /// More than one _id index entry names this data block, so at least one of them is wrong
        /// </summary>
        public bool IsContested(AddressV7 block) => _contested.Contains(block);

        private void LoadPrimary()
        {
            foreach (var collection in _collections)
            {
                var index = collection.Value.Indexes.FirstOrDefault(x => x.Slot == 0);

                if (index != null) _primary.Add(this.WalkIntact(collection.Key, index, true));
            }

            if (_primary.Any(x => x.Intact == false))
            {
                // know the owner of every page before a damaged index takes pages without owner
                this.LoadSecondary();

                foreach (var index in _primary.Where(x => x.Intact == false))
                {
                    this.Report(index, index.Index.Head.PageID, "The start and the end of the _id index are not connected.");
                }

                this.WalkDamaged(_primary, true);
                this.WalkDamaged(_secondary, false);
            }

            this.WalkUnverified(_primary);

            foreach (var pageID in _primary.SelectMany(x => x.Pages))
            {
                foreach (var node in _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _).Nodes)
                {
                    if (node.DataBlock.IsEmpty == false && _referenced.Add(node.DataBlock) == false) _contested.Add(node.DataBlock);
                }
            }
        }

        private void LoadSecondary()
        {
            if (_secondary != null) return;

            _secondary = _collections
                .SelectMany(c => c.Value.Indexes.Where(x => x.Slot > 0).Select(x => this.WalkIntact(c.Key, x, false)))
                .ToList();
        }

        /// <summary>
        /// Find all pages of an index if its head leads to its tail
        /// </summary>
        private IndexPages WalkIntact(string collection, CollectionIndexV7 index, bool report)
        {
            var result = new IndexPages { Collection = collection, Index = index };
            var head = this.FindNode(index.Head);
            var tail = this.FindNode(index.Tail);

            // the first node has nothing before it, the last node has nothing behind it
            if (head == null || tail == null || head.Prev[0].IsEmpty == false || tail.Next[0].IsEmpty == false) return result;

            var visited = this.Walk(result, index.Head.PageID, report);

            if (visited.Contains(index.Tail.PageID) == false)
            {
                result.Unverified.Clear();
                return result;
            }

            result.Intact = true;
            result.Pages.AddRange(visited);
            _owned.UnionWith(visited);

            return result;
        }

        /// <summary>
        /// Find what is left of damaged indexes, from both ends, among the pages without owner
        /// </summary>
        private void WalkDamaged(List<IndexPages> indexes, bool report)
        {
            foreach (var index in indexes.Where(x => x.Intact == false))
            {
                foreach (var pageID in new[] { index.Index.Head.PageID, index.Index.Tail.PageID })
                {
                    this.WalkUnowned(index, pageID, report);
                }
            }
        }

        /// <summary>
        /// Follow links that their target does not confirm, but only to pages that belong to no other index
        /// </summary>
        private void WalkUnverified(List<IndexPages> indexes)
        {
            if (indexes.All(x => x.Unverified.Count == 0) || _allCollectionsReadable == false) return;

            this.LoadSecondary();

            foreach (var index in indexes)
            {
                // a walk can add more links to this list
                for (var i = 0; i < index.Unverified.Count; i++)
                {
                    this.WalkUnowned(index, index.Unverified[i], true);
                }
            }
        }

        private void WalkUnowned(IndexPages index, uint pageID, bool report)
        {
            if (pageID == uint.MaxValue || _owned.Contains(pageID)) return;
            if (_reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _) == null) return;

            var visited = this.Walk(index, pageID, report);

            index.Pages.AddRange(visited);
            _owned.UnionWith(visited);
        }

        /// <summary>
        /// Visit all index pages that are connected with the first one
        /// </summary>
        private HashSet<uint> Walk(IndexPages index, uint firstPageID, bool report)
        {
            var visited = new HashSet<uint> { firstPageID };
            var pending = new Queue<uint>();

            pending.Enqueue(firstPageID);

            while (pending.Count > 0)
            {
                var page = _reader.ReadPage(pending.Dequeue(), PageV7.TYPE_INDEX, out _);

                if (report && page.Damage != null)
                {
                    this.Report(index, page.PageID, $"Index page {page.PageID} is damaged behind entry {page.Nodes.Count} of {page.ItemCount}: {page.Damage}");
                }

                foreach (var node in page.Nodes)
                {
                    for (var level = 0; level < node.Next.Length; level++)
                    {
                        this.Follow(index, node, level, true, visited, pending, report);
                        this.Follow(index, node, level, false, visited, pending, report);
                    }
                }
            }

            return visited;
        }

        private void Follow(IndexPages index, IndexNodeV7 node, int level, bool next, HashSet<uint> visited, Queue<uint> pending, bool report)
        {
            var link = next ? node.Next[level] : node.Prev[level];

            if (link.IsEmpty && level == 0 && report && !node.Position.Equals(next ? index.Index.Tail : index.Index.Head))
            {
                this.Report(index, node.Position.PageID, $"Index entry {node.Position} has no {(next ? "next" : "previous")} entry, but is not at the {(next ? "end" : "start")} of the index");
            }

            if (link.IsEmpty || visited.Contains(link.PageID) || _owned.Contains(link.PageID)) return;

            var page = _reader.ReadPage(link.PageID, PageV7.TYPE_INDEX, out var error);
            var target = page?.FindNode(link.Index);
            var back = target == null || target.Next.Length <= level ? (AddressV7?)null : next ? target.Prev[level] : target.Next[level];

            if (back.HasValue && back.Value.Equals(node.Position))
            {
                visited.Add(link.PageID);
                pending.Enqueue(link.PageID);
                return;
            }

            if (page != null) index.Unverified.Add(link.PageID);

            // All entries are linked on level 0. The upper levels are shortcuts, and losing one loses nothing.
            if (report && level == 0)
            {
                this.Report(index, node.Position.PageID,
                    $"Index entry {node.Position} has a broken link to {link}: " + (error ?? "the target does not link back"));
            }
        }

        /// <summary>
        /// A damaged index is walked more than once, but each problem is reported once
        /// </summary>
        private void Report(IndexPages index, uint pageID, string message)
        {
            if (_reported.Add(index.Collection + "/" + message)) _report(index.Collection, pageID, message);
        }

        private IndexNodeV7 FindNode(AddressV7 address) =>
            address.IsEmpty ? null : _reader.ReadPage(address.PageID, PageV7.TYPE_INDEX, out _)?.FindNode(address.Index);
    }
}
