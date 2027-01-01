using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Finds the pages of each index in a v7 datafile. An index page does not name its index, so a damaged link
    /// could lead into another collection. Pages are therefore joined only by links that both sides confirm, and a
    /// group of joined pages belongs to an index only if no other index claims it as well.
    /// </summary>
    internal sealed partial class IndexMapV7
    {
        private readonly PageReaderV7 _reader;
        private readonly List<KeyValuePair<string, PageV7>> _collections;
        private readonly Dictionary<string, int> _ordinals;
        private readonly Action<string, uint, string> _report;

        private readonly Dictionary<uint, Group> _groups = new Dictionary<uint, Group>();
        private readonly List<Index> _primary = new List<Index>();
        private List<Index> _secondary;
        private bool _isPrimaryLoaded;

        // page whose content is lost => groups with a link to it
        private ILookup<uint, Group> _lostPages;

        // first or last page of an index => the index
        private ILookup<uint, (int Collection, int Slot)> _ends;

        // each lost page is searched once for each index
        private readonly HashSet<(uint, Index)> _searched = new HashSet<(uint, Index)>();

        // data blocks that several entries name => key of one that is linked with its neighbours
        private Dictionary<AddressV7, BsonValue> _linked;

        private readonly DataOwnersV7 _owners = new DataOwnersV7();

        /// <param name="reader">Page source</param>
        /// <param name="collections">Readable collection pages with their collection name</param>
        /// <param name="allCollectionsReadable">False if there can be index pages whose collection is unknown</param>
        /// <param name="report">Receives collection, page and message of each problem in an _id index</param>
        public IndexMapV7(PageReaderV7 reader, IEnumerable<KeyValuePair<string, PageV7>> collections, bool allCollectionsReadable, Action<string, uint, string> report)
        {
            _reader = reader;
            _collections = collections.ToList();
            _ordinals = _collections.Select((x, i) => i).ToDictionary(i => _collections[i].Key);
            this.HasAllCollections = allCollectionsReadable;
            _report = report;

            this.LoadPrimary();
        }

        /// <summary>
        /// All collections and all their _id indexes are free of damage, so every document has its entry
        /// </summary>
        public bool IsIntact { get; private set; }

        /// <summary>False if a collection is lost, which can own what nothing else names</summary>
        public bool HasAllCollections { get; }

        /// <summary>
        /// Pages of the _id index of a collection
        /// </summary>
        public IEnumerable<uint> GetPrimaryPages(string collection) => GetPages(_primary, collection);

        /// <summary>
        /// First entry of the _id index of a collection. It is empty if the collection page has lost this index.
        /// </summary>
        public AddressV7 GetPrimaryHead(string collection) =>
            _primary.FirstOrDefault(x => x.Name == collection)?.Info.Head ?? new AddressV7(uint.MaxValue, ushort.MaxValue);

        /// <summary>
        /// Pages of all other indexes of a collection. They lead to documents that the _id index lost.
        /// </summary>
        public IEnumerable<uint> GetSecondaryPages(string collection)
        {
            this.LoadSecondary();

            return GetPages(_secondary, collection);
        }

        /// <summary>
        /// More than one _id index entry names this data block, so at least one of them is wrong
        /// </summary>
        public bool IsContested(AddressV7 block) => _owners.IsContested(block);

        /// <summary>
        /// An _id index entry names this data block
        /// </summary>
        public bool IsReferenced(AddressV7 block) => _owners.IsReferenced(block);

        /// <summary>
        /// The entries next to this one do not link back, and another entry with the same key and block is linked. Then this one was
        /// written over a part of its page.
        /// </summary>
        public bool IsForeignEntry(IndexNodeV7 node, BsonValue key)
        {
            if (this.IsContested(node.DataBlock) == false || this.IsLinked(node)) return false;

            if (_linked == null)
            {
                var nodes = _primary.SelectMany(x => x.Groups).SelectMany(x => x.Pages).SelectMany(x => _reader.ReadPage(x, out _).Nodes);

                _linked = new Dictionary<AddressV7, BsonValue>();
                foreach (var x in nodes.Where(x => this.IsContested(x.DataBlock) && this.IsLinked(x))) _linked[x.DataBlock] = x.ReadKey();
            }

            return _linked.TryGetValue(node.DataBlock, out var right) && ContentReaderV7.IsSameKey(key, right);
        }

        private bool IsLinked(IndexNodeV7 node) =>
            IsConfirmed(node, this.FindNode(node.Next[0]), 0, true) || IsConfirmed(node, this.FindNode(node.Prev[0]), 0, false);

        /// <summary>
        /// The page is that of a collection that is read
        /// </summary>
        public bool HasCollectionPage(uint pageID) => _collections.Exists(x => x.Value.PageID == pageID);

        /// <summary>
        /// The index page is not part of an index of any readable collection
        /// </summary>
        public bool IsUnowned(uint pageID)
        {
            this.LoadSecondary();

            return _groups.TryGetValue(pageID, out var group) == false || group.Owner == null;
        }

        /// <summary>
        /// Tell whether a data page belongs to the collection. v4 never puts documents of two collections into one page.
        /// </summary>
        /// <param name="collection">Collection name</param>
        /// <param name="pageID">Data page</param>
        /// <param name="certain">Read more indexes if the _id indexes give no clear answer</param>
        public DataOwnerV7 GetOwner(string collection, uint pageID, bool certain)
        {
            var ordinal = _ordinals[collection];
            var owner = _owners.GetOwner(ordinal, pageID);

            if (certain == false || owner == DataOwnerV7.Same || _secondary != null) return owner;

            this.LoadSecondary();

            return _owners.GetOwner(ordinal, pageID);
        }

        private static IEnumerable<uint> GetPages(List<Index> indexes, string collection) =>
            indexes.Where(x => x.Name == collection).SelectMany(x => x.Groups).SelectMany(x => x.Pages);

        private void LoadPrimary()
        {
            for (var i = 0; i < _collections.Count; i++)
            {
                var info = _collections[i].Value.Indexes.FirstOrDefault(x => x.Slot == 0);

                if (info != null) _primary.Add(this.Claim(i, info));
            }

            this.AssignIntact(_primary);

            this.IsIntact = this.HasAllCollections && _primary.Count == _collections.Count &&
                _primary.All(x => x.Intact && x.Groups.All(g => g.Problems.Count == 0));

            if (_primary.Any(x => x.Intact == false || x.Groups.Any(g => g.Unconfirmed.Count > 0 || g.LostPages.Count > 0)))
            {
                // know the claims of all other indexes before a damaged index gets a group
                this.LoadSecondary();
                this.AssignDamaged(_primary);
                this.AddVotes(_secondary, false);
            }

            _isPrimaryLoaded = true;

            foreach (var index in _primary)
            {
                foreach (var problem in index.Groups.SelectMany(x => x.Problems)) _report(index.Name, problem.Key, problem.Value);

                this.ReportForeign(index);

                if (index.Intact == false)
                {
                    _report(index.Name, index.Info.Head.PageID, $"The start and the end of the _id index of collection `{index.Name}` are not connected, or another index has the same");
                }
            }

            this.AddVotes(_primary, true);

            if (_owners.HasConflict) this.LoadSecondary();
        }

        /// <summary>
        /// One wrong link is a damaged link. Several links from one page into an index of another collection show that entries of
        /// that index were written over a part of the page.
        /// </summary>
        private void ReportForeign(Index index)
        {
            foreach (var foreign in index.Groups.SelectMany(x => x.ForeignLinks).Where(x => x.Value > 1))
            {
                if (_groups.TryGetValue(foreign.Key.To, out var group) == false || group.Owner == null || group.Owner.Collection == index.Collection) continue;

                _report(index.Name, foreign.Key.From, $"Index page {foreign.Key.From} of collection `{index.Name}` has {foreign.Value} links into an index of collection `{group.Owner.Name}`, so it can have entries of that index. Documents of `{group.Owner.Name}` can be in `{index.Name}`");
            }
        }

        private void LoadSecondary()
        {
            if (_secondary != null) return;

            _secondary = new List<Index>();

            for (var i = 0; i < _collections.Count; i++)
            {
                foreach (var info in _collections[i].Value.Indexes.Where(x => x.Slot > 0)) _secondary.Add(this.Claim(i, info));
            }

            this.AssignIntact(_secondary);
            this.AssignDamaged(_secondary);

            // while the _id indexes are loaded, they need the claims only: the votes follow
            if (_isPrimaryLoaded) this.AddVotes(_secondary, false);
        }

        private Index Claim(int collection, CollectionIndexV7 info)
        {
            var index = new Index { Collection = collection, Name = _collections[collection].Key, Info = info };
            var head = this.GetGroup(info.Head.PageID);
            var tail = this.GetGroup(info.Tail.PageID);

            head?.Claims.Add(index);
            tail?.Claims.Add(index);

            // the first node has nothing before it, the last node has nothing behind it
            index.Intact = head != null && head == tail && head.IsMisplaced == false &&
                this.FindNode(info.Head)?.Prev[0].IsEmpty == true &&
                this.FindNode(info.Tail)?.Next[0].IsEmpty == true;

            return index;
        }

        /// <summary>
        /// Get the pages of an index if its head or its tail is right, and nothing else leads to other pages or claims these. Otherwise
        /// returns null.
        /// </summary>
        private Group FindByOneEnd(Index index)
        {
            var first = this.GetGroup(index.Info.Head.PageID);
            var last = this.GetGroup(index.Info.Tail.PageID);
            var group = first ?? last;

            if (group == null || (last != null && group != last) || group.IsMisplaced || group.Owner != null || group.Claims.Count > 1) return null;

            var head = this.FindNode(index.Info.Head);
            var tail = this.FindNode(index.Info.Tail);

            return (head?.Slot == index.Info.Slot && head.Prev[0].IsEmpty) || (tail?.Slot == index.Info.Slot && tail.Next[0].IsEmpty) ? group : null;
        }

        /// <summary>
        /// The page of the collection is at its place and has the name that the header gives it
        /// </summary>
        private bool IsNamed(Index index)
        {
            var page = _collections[index.Collection].Value;
            return page.IsMisnamed == false && page.CollectionName == index.Name;
        }

        private void AssignIntact(List<Index> indexes)
        {
            var intact = indexes.Where(x => x.Intact).ToList();
            var twins = new HashSet<Index>(intact.Where(x => _groups[x.Info.Head.PageID].Claims.Count(c => c.Intact) > 1));
            var rightTwins = twins.Where(this.IsNamed).ToLookup(x => _groups[x.Info.Head.PageID]);

            foreach (var index in intact)
            {
                var group = _groups[index.Info.Head.PageID];

                // Two indexes with the same start and end: a part of one collection page was written over another one. The right one
                // is the only one whose page has the right number and name.
                index.Intact = group.Owner == null && (twins.Contains(index) == false || (rightTwins[group].Contains(index) && rightTwins[group].Count() == 1));

                if (index.Intact) Assign(group, index);
            }
        }

        /// <summary>
        /// Give a damaged index the groups that only its own head, tail or links lead to
        /// </summary>
        private void AssignDamaged(List<Index> indexes)
        {
            // an unclaimed or wrongly claimed group can belong to a collection that is lost, unless the index has its start or its end there
            if (this.HasAllCollections == false)
            {
                foreach (var index in indexes.Where(x => x.Intact == false))
                {
                    var group = this.FindByOneEnd(index);

                    if (group != null) Assign(group, index);
                }

                return;
            }

            foreach (var index in indexes.Where(x => x.Intact == false))
            {
                foreach (var pageID in new[] { index.Info.Head.PageID, index.Info.Tail.PageID })
                {
                    var group = this.GetGroup(pageID);

                    if (group == null) this.AssignBehind(pageID, index);
                    else if (group.IsMisplaced == false && group.Owner == null && group.Claims.Count == 1) Assign(group, index);
                }
            }

            // an assigned group can lead to the next one
            var pending = new Queue<Index>(indexes);

            while (pending.Count > 0)
            {
                var index = pending.Dequeue();

                for (var i = 0; i < index.Groups.Count; i++)
                {
                    foreach (var pageID in index.Groups[i].Unconfirmed)
                    {
                        var group = this.GetGroup(pageID);

                        if (group != null && group.IsMisplaced == false && group.Owner == null && group.Claims.All(x => x == index)) Assign(group, index);
                    }

                    foreach (var pageID in index.Groups[i].LostPages) this.AssignBehind(pageID, index);
                }
            }
        }

        /// <summary>
        /// The content of an index page is lost. Its neighbours still have links to it, and each page is part of one index only.
        /// </summary>
        private void AssignBehind(uint pageID, Index index)
        {
            if (pageID < 2 || pageID >= _reader.UsedPages || _searched.Add((pageID, index)) == false) return;

            if (_lostPages == null)
            {
                // read the other index pages, because no link leads to them
                for (uint i = 2; i < _reader.UsedPages; i++)
                {
                    if (_reader.ReadPage(i, out _).PageType == PageV7.TYPE_INDEX) this.GetGroup(i);
                }

                _lostPages = _groups.Values.Distinct().SelectMany(x => x.LostPages.Select(p => (Page: p, Group: x))).ToLookup(x => x.Page, x => x.Group);
                _ends = _collections.SelectMany((x, i) => x.Value.Indexes.SelectMany(y => new[] { y.Head.PageID, y.Tail.PageID }.Distinct().Select(p => (Page: p, End: (i, y.Slot))))).ToLookup(x => x.Page, x => x.End);
            }

            var groups = _lostPages[pageID];

            // another index has a link to it, or starts or ends there
            if (groups.Any(x => (x.Owner != null && x.Owner != index) || x.Claims.Any(c => c != index))) return;
            if (_ends[pageID].Any(x => x.Collection != index.Collection || x.Slot != index.Info.Slot)) return;

            foreach (var group in groups.Where(x => x.Owner == null && x.IsMisplaced == false && _reader.ReadPage(x.Pages[0], out _).Nodes.All(n => n.Slot == index.Info.Slot)))
            {
                Assign(group, index);
            }
        }

        private static void Assign(Group group, Index index)
        {
            group.Owner = index;
            index.Groups.Add(group);
        }

        private void AddVotes(List<Index> indexes, bool primary)
        {
            foreach (var index in indexes)
            {
                foreach (var pageID in index.Groups.SelectMany(x => x.Pages))
                {
                    var page = _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _);

                    // the end of a document can prove later that this is an extend page with a damaged type
                    if (page == null) continue;

                    foreach (var node in page.Nodes)
                    {
                        if (node.DataBlock.IsEmpty == false) _owners.Add(index.Collection, node.DataBlock, primary);
                    }
                }
            }
        }

        /// <summary>
        /// Get the pages that are joined with this one. Each page is visited once, however many indexes name it.
        /// </summary>
        private Group GetGroup(uint pageID)
        {
            if (_groups.TryGetValue(pageID, out var known)) return known;
            if (_reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _) == null) return null;

            var group = new Group();
            var pending = new Queue<uint>();

            _groups[pageID] = group;
            pending.Enqueue(pageID);

            while (pending.Count > 0)
            {
                var page = _reader.ReadPage(pending.Dequeue(), PageV7.TYPE_INDEX, out _);

                group.Pages.Add(page.PageID);

                if (page.Damage != null)
                {
                    AddProblem(group, page.PageID, $"Index page {page.PageID} is damaged behind entry {page.Nodes.Count - page.LastNodes} of {page.ItemCount}: {page.Damage}" + (page.LastNodes > 0 ? $". The last {page.LastNodes} entries of the page start behind the damage" : ""));
                }

                if (page.IsMisnamed && this.IsForeign(page)) group.IsMisplaced = true;

                foreach (var node in page.Nodes)
                {
                    for (var level = 0; level < node.Next.Length; level++)
                    {
                        this.Follow(group, node, level, true, pending);
                        this.Follow(group, node, level, false, pending);
                    }
                }
            }

            return group;
        }

        /// <summary>
        /// The links between the entries of a page name the page itself. If they name another place, as the page header does,
        /// and no entry confirms a link, the page is not where it belongs.
        /// </summary>
        private bool IsForeign(PageV7 page) =>
            page.Nodes.Any(x => x.Next[0].PageID == page.NamedPageID) &&
            page.Nodes.Any(this.IsLinked) == false;

        private void Follow(Group group, IndexNodeV7 node, int level, bool next, Queue<uint> pending)
        {
            var link = next ? node.Next[level] : node.Prev[level];

            if (link.IsEmpty)
            {
                // The first and the last entry have no document. A refused insert leaves an entry with neither link nor document.
                if (level == 0 && node.DataBlock.IsEmpty == false)
                {
                    AddProblem(group, node.Position.PageID, $"Index entry {node.Position} has no {(next ? "next" : "previous")} entry");
                }

                return;
            }

            if (_groups.TryGetValue(link.PageID, out var known) && known == group)
            {
                // the page is part of the group, so a wrong link loses nothing: check only what costs nothing
                if (level == 0 && link.PageID == node.Position.PageID && IsConfirmed(node, this.FindNode(link), level, next) == false)
                {
                    AddProblem(group, link.PageID, $"Index entry {node.Position} has a broken link to {link}: the target does not link back");
                }

                return;
            }

            var page = _reader.ReadPage(link.PageID, PageV7.TYPE_INDEX, out var error);
            var target = page?.FindNode(link.Index);

            if (IsConfirmed(node, target, level, next))
            {
                _groups[link.PageID] = group;
                pending.Enqueue(link.PageID);
                return;
            }

            if (page == null && link.PageID > 1 && link.PageID < _reader.UsedPages) group.LostPages.Add(link.PageID);

            if (page != null)
            {
                group.Unconfirmed.Add(link.PageID);

                if (level == 0)
                {
                    group.ForeignLinks.TryGetValue((node.Position.PageID, link.PageID), out var count);
                    group.ForeignLinks[(node.Position.PageID, link.PageID)] = count + 1;
                }
            }

            // All entries are linked on level 0. The upper levels are shortcuts, and losing one loses nothing.
            if (level == 0)
            {
                AddProblem(group, node.Position.PageID,
                    $"Index entry {node.Position} has a broken link to {link}: " + (error ?? "the target does not link back"));
            }
        }

        private static bool IsConfirmed(IndexNodeV7 node, IndexNodeV7 target, int level, bool next) =>
            target != null && target.Next.Length > level && (next ? target.Prev[level] : target.Next[level]).Equals(node.Position);

        private static void AddProblem(Group group, uint pageID, string message) =>
            group.Problems.Add(new KeyValuePair<uint, string>(pageID, message));

        private IndexNodeV7 FindNode(AddressV7 address) =>
            address.IsEmpty ? null : _reader.ReadPage(address.PageID, PageV7.TYPE_INDEX, out _)?.FindNode(address.Index);
    }
}
