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
        private readonly HashSet<uint> _missingPages = new HashSet<uint>();

        // first extend pages, and those that a data block names
        private readonly HashSet<uint> _starts = new HashSet<uint>();
        private readonly HashSet<uint> _named = new HashSet<uint>();
        private readonly HashSet<uint> _damagedPages = new HashSet<uint>();
        private readonly List<Action> _unproven = new List<Action>();

        /// <summary>Blocks that were returned as document or reported as lost, by their place in the page</summary>
        public BlockSetV7 Blocks { get; } = new BlockSetV7();

        /// <summary>First extend page => first document that was returned from it</summary>
        public Dictionary<uint, AddressV7> Chains { get; } = new Dictionary<uint, AddressV7>();

        /// <summary>Extend pages that are known to belong to several documents</summary>
        public HashSet<uint> SharedChains { get; } = new HashSet<uint>();

        /// <summary>Blocks that lead to the extend pages of a document with another _id</summary>
        public HashSet<AddressV7> Mismatched { get; } = new HashSet<AddressV7>();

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
        /// A document with extend pages was returned. Report it if another one has the same pages.
        /// </summary>
        public void AddChain(string collection, DataBlockV7 block, BsonValue id)
        {
            if (this.Chains.TryGetValue(block.ExtendPageID, out var other))
            {
                _report.Add(collection, block.Position.PageID, PageType.Data, $"The documents at {other} and {block.Position} (_id {ReportV7.Shorten(id)}) have the same extend page {block.ExtendPageID}, so one of them has the content of the other");
                this.SharedChains.Add(block.ExtendPageID);
            }
            else
            {
                this.Chains[block.ExtendPageID] = block.Position;
            }
        }

        /// <summary>
        /// Read a document, unless it is known that it is not the wanted one or that its extend pages belong to another one
        /// </summary>
        public ContentV7 ReadContent(CollectionStateV7 state, DataBlockV7 block, BsonValue wanted)
        {
            var known = _contents.GetKnown(block, wanted);

            if (known != null) return known;

            // many blocks can lead to them, so refuse them before they are read
            if (block.IsExtended && this.SharedChains.Contains(block.ExtendPageID))
            {
                return new ContentV7 { Error = PageV7.Damaged($"its extend page {block.ExtendPageID} belongs to several other documents"), IsTaken = true };
            }

            if (block.IsExtended && state.Chains.Contains(block.ExtendPageID))
            {
                return new ContentV7 { Error = PageV7.Damaged($"its extend page {block.ExtendPageID} belongs to the document at {this.Chains[block.ExtendPageID]}"), IsTaken = true };
            }

            return _contents.Read(block, wanted);
        }

        /// <summary>
        /// Read a late document, unless it is known that it is not a chunk: many entries can lead to the same large one
        /// </summary>
        public ContentV7 ReadLate(CollectionStateV7 state, LateDocumentV7 late)
        {
            var known = _contents.GetKnown(late.Block);

            return state.IsChunks && known?.Id is object && ContentReaderV7.TryConvertChunkId(known.Id, out _) == false ? known : this.ReadContent(state, late.Block, late.Key);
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
            // leads to them.
            var isTailUsed = _reader.IsEndExceeded || this.HasGaps;

            // the end of the database is a number in the header, and can be damaged as well
            var end = _reader.IsInterrupted ? _reader.UsedPages : _reader.FilePages;
            var last = 0u;

            // v4 reserves page 1 for its file locks and never writes a page there
            for (uint pageID = 2; pageID < end; pageID++)
            {
                var page = _reader.ReadPage(pageID, out _);

                if (page.PageType == 0) continue;

                if (pageID >= _reader.UsedPages)
                {
                    // the rest of the file can hold old copies of pages, which name another place
                    if (page.IsMisnamed || page.PageType > PageV7.TYPE_EXTEND) continue;

                    last = pageID;

                    if (isTailUsed == false) continue;
                }

                // tells about a wrong page id
                _reader.ReadPage(pageID, page.PageType, out _);

                if (page.PageType == PageV7.TYPE_HEADER || page.PageType > PageV7.TYPE_EXTEND)
                {
                    _report.Add(null, pageID, PageType.Empty, $"Page {pageID} cannot be read: it has the unknown type {page.PageType}");
                }

                if (page.PageType == PageV7.TYPE_DATA) this.ReportUnreachable(page);
                if (page.PageType == PageV7.TYPE_EXTEND && page.PrevPageID == uint.MaxValue && page.IsMisnamed == false) _starts.Add(pageID);
                if (page.PageType == PageV7.TYPE_INDEX && _hasLostCollection && _indexes.IsUnowned(pageID)) this.ReportMissing(page);
            }

            // their data blocks are lost, or have a damaged link and lead to another document
            foreach (var part in LossV7.Split(_starts.Where(x => _named.Contains(x) == false)))
            {
                this.HasGaps = true;
                _report.Add(null, part[0], PageType.Data, $"No data block leads to the extend pages of {part.Count} document(s), so their data blocks are lost or damaged. The first page of each: {string.Join(", ", part)}");
            }

            // a document of a lost collection with the right _id looks the same as the right one
            if (this.HasGaps)
            {
                foreach (var add in _unproven) add();
            }

            if (last > 0 && (isTailUsed || this.HasGaps))
            {
                _report.Add(null, 0, PageType.Header, $"The header names {_reader.Header.LastPageID} as the last page, but the pages up to {last} are in use. This can also be the rest of an interrupted write");
            }
        }

        /// <summary>
        /// An index of a lost collection is all that still tells about documents on pages that cannot be read
        /// </summary>
        private void ReportMissing(PageV7 indexPage)
        {
            foreach (var group in indexPage.Nodes.Where(x => x.DataBlock.IsEmpty == false).GroupBy(x => x.DataBlock.PageID))
            {
                if (_missingPages.Contains(group.Key)) continue;

                var page = _reader.ReadPage(group.Key, PageV7.TYPE_DATA, out var error);

                if (page != null)
                {
                    if (group.All(x => page.FindBlocks(x.DataBlock.Index).Count > 0)) continue;

                    error = "some of its documents are missing";
                }

                _missingPages.Add(group.Key);
                _report.Add(null, group.Key, PageType.Data, $"Data page {group.Key} is named by index page {indexPage.PageID}, whose collection is unknown, but {error}");
            }
        }

        private void ReportUnreachable(PageV7 page)
        {
            this.ReportDamagedPage(null, page);
            this.ReportSharedChains(page);

            foreach (var block in page.Blocks.Where(x => x.IsExtended)) _named.Add(block.ExtendPageID);

            foreach (var part in LossV7.Split(page.Blocks.Where(x => this.Blocks.Add(x.Place))))
            {
                this.HasGaps = true;

                var names = part.Select(x =>
                {
                    var content = _contents.GetKnown(x) ?? _contents.Read(x, null);

                    // only other blocks can lead to the same extend pages
                    if (x.IsExtended) _contents.Remember(x, content);

                    var id = content.Id;

                    return x.Position + (id == null ? " (unreadable)" : $" (_id {ReportV7.Shorten(id)})");
                });

                _report.Add(null, page.PageID, PageType.Data, $"{part.Count} document(s) on page {page.PageID} were not copied, because no readable index leads to them, so their collection is unknown: {string.Join(", ", names)}");
            }
        }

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

        public void ReportDamagedPage(string collection, PageV7 page)
        {
            if (page.Damage == null || _damagedPages.Add(page.PageID) == false) return;

            _report.Add(collection, page.PageID, PageType.Data, $"Data page {page.PageID} is damaged behind document {page.Blocks.Count} of {page.ItemCount}: {page.Damage}");
        }
    }
}
