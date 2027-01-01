using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// A damaged page header, block flag or index node hides documents without an error. Usually the data pages and the
    /// primary key complete each other. When both are damaged, only these contradictions tell that something is missing.
    /// </summary>
    internal partial class FileReaderV8
    {
        // typed collection pages, by the collection number that they store
        private readonly Dictionary<uint, List<uint>> _collectionPages = new Dictionary<uint, List<uint>>();

        private readonly HashSet<uint> _pagesWithLostSlots = new HashSet<uint>();

        private void ReportContradictions(BasePage page, PageInfo pageInfo)
        {
            switch (page.PageType)
            {
                case PageType.Data:
                case PageType.Index:
                    var used = 0;

                    for (var i = 0; i <= page.HighestIndex && i < byte.MaxValue; i++)
                    {
                        if (page.HighestIndex != byte.MaxValue && page.Buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) != 0) used++;
                    }

                    if (used != page.ItemsCount)
                    {
                        if (used < page.ItemsCount) _pagesWithLostSlots.Add(page.PageID);

                        this.HandleError($"Page {page.PageID} counts {page.ItemsCount} items, but has {used} slots in use: some of them can be lost", pageInfo);
                    }
                    break;

                case PageType.Empty:
                    // Deleting a page clears its content
                    for (var i = PAGE_HEADER_SIZE; i < PAGE_SIZE; i++)
                    {
                        if (page.Buffer[i] == 0) continue;

                        _hasUnreadablePages = true;
                        this.HandleError($"Page {page.PageID} has content, but is marked as empty: its content can be lost", pageInfo);
                        break;
                    }
                    break;

                case PageType.Header:
                    if (pageInfo.PageID == 0) break;

                    _hasUnreadablePages = true;
                    this.HandleError($"Page {page.PageID} is marked as a file header: its content can be lost", pageInfo);
                    break;

                case PageType.Collection:
                case PageType.VectorIndex:
                case PageType.Schema:
                    break;

                default:
                    _hasUnreadablePages = true;
                    this.HandleError($"Page {page.PageID} has the unknown type {(byte)page.PageType}: its content can be lost", pageInfo);
                    break;
            }
        }

        /// <summary>The slots of the index nodes tell which indexes the collection page lost.</summary>
        private void ReportLostIndexes(DocumentScan scan, HashSet<byte> slots)
        {
            var result = this.ReadPage(scan.ColID, out var pageInfo);

            // LoadIndexes reports a damaged collection page
            this.EnsureAnswer(result, pageInfo);
            if (result.Fail) return;

            HashSet<byte> known;

            try
            {
                known = new HashSet<byte>(new CollectionPage(result.Value.Buffer).GetCollectionIndexes().Select(x => x.Slot));
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                return;
            }

            // Every collection gets the primary key again
            foreach (var slot in slots.Where(x => x != PRIMARY_KEY_SLOT && !known.Contains(x)).OrderBy(x => x))
            {
                this.HandleError($"Collection '{scan.Collection}' has nodes in slot {slot}, but no such index: it is lost, or an old release dropped it", pageInfo);
            }
        }

        /// <summary>A continuation block that no document uses can be the start of a document, or the rest of a lost one.</summary>
        private void ReportUnusedBlocks(DocumentScan scan)
        {
            foreach (var block in scan.Continuations.Where(x => !scan.BlockUsers.ContainsKey(x)))
            {
                this.HandleError($"Data block {block} of collection '{scan.Collection}' belongs to no document: it can be a part of a lost one", new PageInfo { PageID = block.PageID, ColID = scan.ColID });
            }
        }

        /// <summary>A page with only continuation blocks does not prove that the collection it names exists.</summary>
        private bool HasDocumentStart(uint pageID)
        {
            var result = this.ReadPage(pageID, out var pageInfo);

            this.EnsureAnswer(result, pageInfo);
            if (result.Fail) return false;

            for (var i = 0; i <= result.Value.HighestIndex && i < byte.MaxValue; i++)
            {
                try
                {
                    if (result.Value.Buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) == 0) continue;

                    ReadBlock(result.Value.Buffer, new PageAddress(pageID, (byte)i), out var extend, out _);

                    if (!extend) return true;
                }
                catch (LiteException)
                {
                    return true; // reading the documents reports it
                }
            }

            return false;
        }

        /// <summary>Without the other blocks reading a document fails, but the _id comes first. Null when it cannot be read.</summary>
        private static BsonValue ReadFirstID(BufferSlice data)
        {
            using var reader = new BufferReader(data, true);

            return reader.ReadDocument(new HashSet<string> { "_id" }).Value["_id"];
        }

        /// <summary>The documents that start on a data page, except those in a damaged slot. An _id that cannot be read is null.</summary>
        private static IEnumerable<(PageAddress Address, BsonValue ID)> GetDocumentStarts(uint pageID, BasePage page)
        {
            for (var i = 0; i <= page.HighestIndex && i < byte.MaxValue; i++)
            {
                if (page.Buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) == 0) continue;

                var address = new PageAddress(pageID, (byte)i);
                BsonValue id;

                try
                {
                    var data = ReadBlock(page.Buffer, address, out var extend, out _);

                    if (extend) continue;

                    id = ReadFirstID(data);
                }
                catch (LiteException)
                {
                    continue;
                }

                yield return (address, id);
            }
        }

        /// <summary>The primary key of this collection leads to at least one of its documents.</summary>
        private bool HasDocuments(uint colID)
        {
            // Data pages tell their collection themselves, and are found without the primary key
            var others = new HashSet<uint>(_collectionsDataPages.Where(x => x.Key != colID).SelectMany(x => x.Value));

            return _collectionsIndexPages[colID].SelectMany(x => this.ReadPrimaryKeys(x))
                .Any(x => !others.Contains(x.Value.PageID) && this.IsDocumentAt(colID, x.Key, x.Value, out _));
        }

        /// <summary>
        /// Name the collections whose name is lost after their collection page. Many of them can need more space than their
        /// old names had: use the shortest possible names then.
        /// </summary>
        private void NameCollections(ICollection<uint> unnamed)
        {
            var names = new HashSet<string>(_collections.Keys, StringComparer.OrdinalIgnoreCase);
            var given = new Dictionary<uint, string>();

            foreach (var colID in unnamed.OrderBy(x => x))
            {
                var name = "col_" + colID;

                // The list can hold a collection of this name: its documents must not get mixed with these
                while (!names.Add(name)) name += "_";

                given[colID] = name;
            }

            // type, end of name and page ID of each entry; length and end of the list
            if (names.Sum(x => Encoding.UTF8.GetByteCount(x) + 6) + 5 > HeaderPage.COLLECTIONS_SIZE - ERROR_REPORT_SPACE)
            {
                names = new HashSet<string>(_collections.Keys, StringComparer.OrdinalIgnoreCase);

                using (var candidates = GetShortNames().GetEnumerator())
                {
                    foreach (var colID in given.Keys.ToArray())
                    {
                        while (candidates.MoveNext() && !names.Add(candidates.Current)) { }

                        given[colID] = candidates.Current;
                    }
                }
            }

            foreach (var item in given)
            {
                _collections[item.Value] = item.Key;

                this.HandleError($"The name of collection page {item.Key} is lost, its documents are in '{item.Value}'", new PageInfo { PageID = item.Key, ColID = item.Key });
            }
        }

        // the collection "_rebuild_errors" and what the header reserves
        private const int ERROR_REPORT_SPACE = 40;

        private static IEnumerable<string> GetShortNames()
        {
            const string FIRST = "abcdefghijklmnopqrstuvwxyz_";
            const string NEXT = "abcdefghijklmnopqrstuvwxyz_0123456789";

            IEnumerable<string> names = FIRST.Select(x => x.ToString());

            while (true)
            {
                foreach (var name in names) yield return name;

                var shorter = names;
                names = shorter.SelectMany(x => NEXT.Select(y => x + y));
            }
        }
    }
}
