using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Keeps account of all data blocks of a v7 datafile while the collections are read, and reports at the end what no
    /// collection asked for.
    /// </summary>
    internal sealed class AccountV7
    {
        private readonly PageReaderV7 _reader;
        private readonly ContentReaderV7 _contents;
        private readonly ReportV7 _report;
        private readonly IndexMapV7 _indexes;
        private readonly bool _hasLostCollection;
        private readonly HashSet<AddressV7> _missing = new HashSet<AddressV7>();

        // first extend pages, and those that a data block names
        private readonly HashSet<uint> _starts = new HashSet<uint>();
        private readonly HashSet<uint> _named = new HashSet<uint>();
        private readonly HashSet<uint> _damagedPages = new HashSet<uint>();
        private readonly BlockSetV7 _copies = new BlockSetV7();
        private readonly BlockSetV7 _secondCopies = new BlockSetV7();
        private readonly List<Action> _unproven = new List<Action>();

        /// <summary>Blocks that were returned as document or reported as lost, by their place in the page</summary>
        public BlockSetV7 Blocks { get; } = new BlockSetV7();

        /// <summary>First extend page => first document that was returned from it</summary>
        public Dictionary<uint, AddressV7> Chains { get; } = new Dictionary<uint, AddressV7>();

        /// <summary>Extend pages that are known to belong to several documents</summary>
        public HashSet<uint> SharedChains { get; } = new HashSet<uint>();

        /// <summary>Blocks that lead to the extend pages of a document with another _id</summary>
        public HashSet<AddressV7> Mismatched { get; } = new HashSet<AddressV7>();

        /// <summary>Blocks that lead to another document. The one of an entry with such a block was read from its first extend page</summary>
        public BlockSetV7 Replaced { get; } = new BlockSetV7();

        /// <summary>A collection is lost, or has fewer documents than v4 counted</summary>
        public bool HasGaps { get; set; }

        public AccountV7(PageReaderV7 reader, ContentReaderV7 contents, IndexMapV7 indexes, ReportV7 report, bool hasLostCollection)
        {
            _indexes = indexes;
            _hasLostCollection = hasLostCollection;
            this.HasGaps = hasLostCollection;
            _reader = reader;
            _contents = contents;
            _report = report;
        }

        /// <summary>
        /// Read a document, unless it is known that it is not the wanted one or that its extend pages belong to another one
        /// </summary>
        public ContentV7 ReadContent(CollectionStateV7 state, DataBlockV7 block, BsonValue wanted) =>
            _contents.GetKnown(block, wanted) ?? this.FindTaken(state, block) ?? _contents.Read(block, wanted);

        /// <summary>
        /// Read a late document, unless it is known that it is not a chunk: many entries can lead to the same large one
        /// </summary>
        public ContentV7 ReadLate(CollectionStateV7 state, LateDocumentV7 late, DataBlockV7 block)
        {
            var known = _contents.GetKnown(block);

            return state.IsChunks && known?.Id is object && ContentReaderV7.TryConvertChunkId(known.Id, out _) == false ? known : this.ReadContent(state, block, late.Key);
        }

        /// <summary>
        /// The link of this block or of its entry is damaged, and it was found out where the document of the entry starts. Returns false
        /// if another block has it.
        /// </summary>
        public bool AddStart(DataBlockV7 start, DataBlockV7 block)
        {
            this.Mismatched.Add(block.Place);

            if (_named.Add(start.ExtendPageID) == false) return false;
            if (start.Place.Equals(block.Place) == false) this.Replaced.Add(block.Place);

            return true;
        }

        /// <summary>
        /// Documents that only their own index entry confirms. That is a doubt only if the file has gaps.
        /// </summary>
        public void AddUnproven(string collection, int count, string first)
        {
            _unproven.Add(() => _report.Add(collection, 0, PageType.Data, $"{count} document(s) of collection `{ReportV7.Shorten(collection)}` were read, but nothing but their own index entry confirms it, and other parts of the file are lost. They can belong to another collection. The first is at {first}"));
        }

        /// <summary>
        /// Report each document in the file that was neither returned nor reported. Its collection is unknown,
        /// because v7 data pages do not name it.
        /// </summary>
        public void ReportUnreachable()
        {
            // v4 leaves pages of an undone write behind the end of the database. They matter only if something is missing or
            // leads to them. The pages in front of them can still show a gap.
            var isEndExceeded = _reader.IsEndExceeded;

            // the end of the database is a number in the header, and can be damaged as well
            var end = _reader.IsInterrupted ? _reader.UsedPages : _reader.FilePages;
            var last = 0u;
            var unowned = new List<KeyValuePair<uint, byte>>();

            // v4 reserves page 1 for its file locks and never writes a page there
            // and a page whose place is behind the end of a truncated file can have been read from another one
            var pages = Enumerable.Range(2, (int)Math.Max(0, end - 2)).Select(x => (uint)x).Concat(_reader.CutOffPages);

            foreach (var pageID in pages)
            {
                var page = _reader.ReadPage(pageID, out _);

                if (page == null || page.PageType == 0) continue;

                if (pageID >= _reader.ExpectedPages)
                {
                    // the rest of the file can hold old copies of pages, which name another place
                    if (page.IsMisnamed || page.PageType > PageV7.TYPE_EXTEND) continue;

                    last = pageID;

                    if (page.PageType == PageV7.TYPE_COLLECTION && page.Damage == null && _indexes.HasCollectionPage(pageID) == false)
                    {
                        _report.Add(page.CollectionName, pageID, PageType.Collection, $"Page {pageID} behind the last page of the header is that of a collection {(page.CollectionName == null ? "whose name is lost" : $"`{ReportV7.Shorten(page.CollectionName)}`")}. It was not read. Either it is the rest of an interrupted write, or the header is an old copy and collections are missing");
                    }

                    if (isEndExceeded == false && this.HasGaps == false) continue;
                }

                // tells about a wrong page id
                _reader.ReadPage(pageID, page.PageType, out _);

                if (page.PageType == PageV7.TYPE_HEADER || page.PageType > PageV7.TYPE_EXTEND)
                {
                    _report.Add(null, pageID, PageType.Empty, $"Page {pageID} cannot be read: it has the unknown type {page.PageType}");
                }

                if (page.PageType == PageV7.TYPE_DATA) this.ReportUnreachable(page);
                if (page.PageType == PageV7.TYPE_EXTEND && page.PrevPageID == uint.MaxValue && page.IsMisnamed == false) _starts.Add(pageID);
                if (page.PageType == PageV7.TYPE_INDEX && _hasLostCollection && _indexes.IsUnowned(pageID) && page.Nodes.Count > 0) unowned.Add(new KeyValuePair<uint, byte>(pageID, page.Nodes[0].Slot));
            }

            // the keys of the _id index tell the most
            foreach (var item in unowned.OrderBy(x => x.Value)) this.ReportMissing(_reader.ReadPage(item.Key, out _));

            foreach (var part in LossV7.Split(_reader.MovedPages))
            {
                _report.Add(null, part[0].Key, PageType.Empty, $"{part.Count} page(s) were read from another place, because the page headers tell where they belong: {string.Join(", ", part.Select(x => $"{x.Key} from {x.Value}"))}");
            }

            // their data blocks are lost, or have a damaged link and lead to another document
            foreach (var part in LossV7.Split(_starts.Where(x => _named.Contains(x) == false && _contents.IsJoined(x) == false)))
            {
                this.HasGaps = true;
                _report.Add(null, part[0], PageType.Data, $"No data block leads to the extend pages of {part.Count} document(s), so their data blocks are lost or damaged. The first page of each: {string.Join(", ", part.Select(DescribeStart))}");
            }

            // a document of a lost collection with the right _id looks the same as the right one
            if (this.HasGaps)
            {
                foreach (var add in _unproven) add();
            }

            if (last > 0 && (isEndExceeded || this.HasGaps))
            {
                _report.Add(null, 0, PageType.Header, $"The header names {_reader.Header.LastPageID} as the last page, but the pages up to {last} are in use. This can also be the rest of an interrupted write");
            }
        }

        private string DescribeStart(uint pageID)
        {
            var id = _contents.ReadStart(pageID);

            return id is null ? pageID.ToString() : $"{pageID} (_id {ReportV7.Shorten(id)})";
        }

        /// <summary>
        /// An index of a lost collection is all that still tells about documents on pages that cannot be read
        /// </summary>
        private void ReportMissing(PageV7 indexPage)
        {
            foreach (var group in indexPage.Nodes.Where(x => x.HasDocument).GroupBy(x => x.DataBlock.PageID))
            {
                var page = _reader.ReadPage(group.Key, PageV7.TYPE_DATA, out var error);
                var missing = page == null ? group.ToList() : group.Where(x => page.FindBlocks(x.DataBlock.Index).Count == 0).ToList();


                foreach (var part in LossV7.Split(missing.Where(x => _missing.Add(x.DataBlock))))
                {
                    var names = part.Select(x => $"{x.DataBlock} for {LossV7.Describe(x, x.Slot == 0)}");

                    _report.Add(null, group.Key, PageType.Data, $"{part.Count} document(s) of a collection that is unknown were not found on page {group.Key}, because {error ?? "there is no such data block"}: {string.Join(", ", names)}");
                }
            }
        }

        private void ReportUnreachable(PageV7 page)
        {
            this.ReportDamagedPage(null, page);
            this.ReportSharedChains(page);

            foreach (var block in page.Blocks.Where(x => x.IsExtended)) _named.Add(block.ExtendPageID);

            foreach (var part in LossV7.Split(page.Blocks.Where(x => this.Blocks.Add(x.Place) && this.IsReadCopy(x) == false)))
            {
                this.HasGaps = true;

                var names = part.Select(x =>
                {
                    var content = _contents.GetKnown(x) ?? _contents.Read(x, null);

                    // only other blocks can lead to the same extend pages
                    if (x.IsExtended) _contents.Remember(x, content);

                    var id = content.Id;

                    return x.Position + (id == null ? page.FindBlocks(x.Position.Index).Count > 1 ? " (unreadable, and another one has this number)" : " (unreadable)" : $" (_id {ReportV7.Shorten(id)})");
                });

                _report.Add(null, page.PageID, PageType.Data, $"{part.Count} document(s) on page {page.PageID} were not copied, because no index of a known collection leads to them: {string.Join(", ", names)}");
            }
        }

        /// <summary>
        /// An old copy of a part of the page can have the same block again, with the same number and the same extend pages. A block with a
        /// wrong link can lead to a document that was read, and a row names it already.
        /// </summary>
        private bool IsReadCopy(DataBlockV7 block) => block.IsExtended && this.Chains.TryGetValue(block.ExtendPageID, out var read) && (read.Equals(block.Position) || this.Replaced.Contains(block.Place));

        /// <summary>
        /// A returned document has the extend pages of a block that was not returned. Nothing tells which block has the
        /// damaged link, unless the _id of the document did not fit to the other block.
        /// </summary>
        private void ReportSharedChains(PageV7 page)
        {
            foreach (var block in page.Blocks.Where(x => x.IsExtended && this.Mismatched.Contains(x.Place) == false))
            {
                if (this.Chains.TryGetValue(block.ExtendPageID, out var other) == false || other.Equals(block.Position)) continue;
                if (this.SharedChains.Add(block.ExtendPageID) == false) continue;

                _report.Add(null, page.PageID, PageType.Data, $"The document at {other} was read, but the document at {block.Position} has the same extend page {block.ExtendPageID}. One of them has the content of the other");
            }
        }

        /// <summary>
        /// A document can belong to several collections. Returns false if two have it already, because more copies would only multiply
        /// the size of a hostile file.
        /// </summary>
        public bool AddCopy(DataBlockV7 block) => _copies.Add(block.Place) || _secondCopies.Add(block.Place);

        /// <summary>
        /// Get an error if the extend pages of the block belong to another document that was read. Otherwise returns null.
        /// </summary>
        public ContentV7 FindTaken(CollectionStateV7 state, DataBlockV7 block)
        {
            if (block.IsExtended == false) return null;

            var isShared = this.SharedChains.Contains(block.ExtendPageID);

            if (isShared == false && state.Chains.Contains(block.ExtendPageID) == false) return null;

            var owner = isShared ? "several other documents" : $"the document at {this.Chains[block.ExtendPageID]}";

            return new ContentV7 { Error = PageV7.Damaged($"its extend page {block.ExtendPageID} belongs to {owner}"), IsTaken = true };
        }

        /// <summary>
        /// A document with extend pages was read. No other one can have the same pages.
        /// </summary>
        public void AddChain(string collection, DataBlockV7 block, BsonValue id)
        {
            if (this.Chains.TryGetValue(block.ExtendPageID, out var other) == false)
            {
                this.Chains[block.ExtendPageID] = block.Position;
                return;
            }

            _report.Add(collection, block.Position.PageID, PageType.Data, other.Equals(block.Position) ?
                $"The document at {other} (_id {ReportV7.Shorten(id)}) was read twice, because entries of several collections lead to it" :
                $"The documents at {other} and {block.Position} (_id {ReportV7.Shorten(id)}) have the same extend page {block.ExtendPageID}, so one of them has the content of the other");

            this.SharedChains.Add(block.ExtendPageID);
        }

        public void ReportDamagedPage(string collection, PageV7 page)
        {
            if (page.Damage == null || _damagedPages.Add(page.PageID) == false) return;

            if (page.IsStartLost)
            {
                _report.Add(collection, page.PageID, PageType.Data, $"The start of data page {page.PageID} is lost. {page.LastBlocks} document(s) were found behind the lost part");
                return;
            }

            _report.Add(collection, page.PageID, PageType.Data, $"Data page {page.PageID} is damaged behind document {page.Blocks.Count - page.LastBlocks} of {page.ItemCount}: {page.Damage}" +
                (page.LastBlocks > 0 ? $". The last {page.LastBlocks} document(s) of the page start behind the damage" : ""));
        }
    }
}
