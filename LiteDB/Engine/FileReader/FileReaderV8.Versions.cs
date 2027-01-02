using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        // positions in the log of the committed versions that a later one replaced, oldest first
        private readonly Dictionary<uint, List<long>> _replacedVersions = new Dictionary<uint, List<long>>();

        private readonly Dictionary<(uint PageID, uint ColID), bool> _replacedPages = new Dictionary<(uint PageID, uint ColID), bool>();

        // the commit that wrote the last version of a page, and all pages of each commit
        private readonly Dictionary<uint, int> _lastCommits = new Dictionary<uint, int>();
        private readonly HashSet<(int Commit, uint PageID)> _committedPages = new HashSet<(int Commit, uint PageID)>();
        private int _commits;

        // documents of a page in the wrong place that its collection does not have
        private readonly HashSet<PageAddress> _strayDocuments = new HashSet<PageAddress>();

        // the primary keys of a collection, read only for a page that two collections claim
        private readonly Dictionary<uint, SortedDictionary<BsonValue, PageAddress>> _addresses = new Dictionary<uint, SortedDictionary<BsonValue, PageAddress>>();

        private void UseLogPage(PagePosition page)
        {
            // Commits write a page in the order of the log. A damaged ID can put an old version into a later commit.
            if (_logIndexMap.TryGetValue(page.PageID, out var later) && later > page.Position)
            {
                this.HandleError($"Log page {page.Position / PAGE_SIZE} has the transaction ID of a later commit, but the log has a newer version of page {page.PageID}: changes of its own commit can be lost",
                    new PageInfo { Origin = FileOrigin.Log, PageID = page.PageID, Position = page.Position });
                return;
            }

            _lastCommits[page.PageID] = _commits;
            _committedPages.Add((_commits, page.PageID));

            if (_logIndexMap.TryGetValue(page.PageID, out var replaced))
            {
                if (!_replacedVersions.TryGetValue(page.PageID, out var versions)) _replacedVersions[page.PageID] = versions = new List<long>();

                versions.Add(replaced);
            }

            _logIndexMap[page.PageID] = page.Position;
        }

        /// <summary>
        /// The versions of a data page of this collection that a later one in the log replaced, newest first. The oldest is
        /// the one in the data file.
        /// </summary>
        private IEnumerable<(PageBuffer Buffer, PageInfo PageInfo)> GetReplacedVersions(uint pageID, uint colID)
        {
            if (_checksums.Enabled || !_logIndexMap.ContainsKey(pageID)) yield break;

            _replacedVersions.TryGetValue(pageID, out var versions);

            for (var i = versions?.Count ?? 0; i >= 0; i--)
            {
                var pageInfo = new PageInfo
                {
                    PageID = pageID,
                    Origin = i == 0 ? FileOrigin.Data : FileOrigin.Log,
                    Position = i == 0 ? BasePage.GetPagePosition(pageID) : versions[i - 1],
                    PageType = PageType.Data,
                    ColID = colID
                };
                var stream = i == 0 ? _dataStream : _logStream;
                var buffer = new PageBuffer(new byte[PAGE_SIZE], 0, 0);

                stream.Position = pageInfo.Position;

                if (stream.ReadFully(buffer.Array, 0, PAGE_SIZE) != PAGE_SIZE || buffer.ReadUInt32(BasePage.P_PAGE_ID) != pageID) continue;

                // All documents of the older versions were deleted
                if (buffer.ReadByte(BasePage.P_PAGE_TYPE) == (byte)PageType.Empty) yield break;

                if (buffer.ReadByte(BasePage.P_PAGE_TYPE) == (byte)PageType.Data && buffer.ReadUInt32(BasePage.P_COL_ID) == colID)
                {
                    yield return (buffer, pageInfo);
                }
            }
        }

        /// <summary>
        /// Another page is in the place of this one: it has another type or owner, or a document that the primary key has at
        /// another address, or no document where the primary key has one. Damage inside of the right page is no reason to use
        /// an older version: its first and last block could then come from two versions of a document.
        /// </summary>
        private bool IsReplaced(uint pageID, uint colID)
        {
            if (_checksums.Enabled || !_logIndexMap.ContainsKey(pageID)) return false;
            if (_replacedPages.TryGetValue((pageID, colID), out var isReplaced)) return isReplaced;

            var result = this.ReadPage(pageID, out var pageInfo, true);

            this.EnsureAnswer(result, pageInfo);

            if (result.Fail) return false;

            if (result.Value.PageType != PageType.Data || this.GetOwner(result.Value) != colID) isReplaced = true;
            else if (_scan?.ColID == colID && _scan.Keys.Count > 0)
            {
                _scan.KeyHashes ??= new HashSet<int>(_scan.Keys.Values);

                var isRight = false;

                foreach (var start in GetDocumentStarts(pageID, result.Value).Where(x => !x.ID.IsNull && _scan.Owners?.IsOnlyOfVector(x.Address) != true))
                {
                    var id = start.ID.GetHashCode();

                    // No document of another page is at its own address here. The damage is elsewhere then, maybe in a key.
                    if (_scan.Keys.TryGetValue(start.Address, out var key) && key == id) isRight = true;
                    else if (_scan.KeyHashes.Contains(id)) isReplaced = true;
                }

                for (var i = 0; i <= result.Value.HighestIndex && i < byte.MaxValue && !isReplaced && !isRight; i++)
                {
                    isReplaced = this.IsOtherBlock(result.Value.Buffer, new PageAddress(pageID, (byte)i));
                }

                isReplaced &= !isRight;
            }

            // Before the scan of this collection its keys are unknown
            if (isReplaced || _scan?.ColID == colID) _replacedPages[(pageID, colID)] = isReplaced;

            return isReplaced;
        }

        /// <summary>
        /// An intact block that continues a document is where the primary key has the start of one, and an older version
        /// has that document. Otherwise the key is the damaged part.
        /// </summary>
        private bool IsOtherBlock(BufferSlice page, PageAddress address)
        {
            if (!_scan.Keys.TryGetValue(address, out var key) || page.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0) return false;

            try
            {
                var data = ReadBlock(page, address, out var extend, out _);

                // The flag alone can be damaged
                return extend && IsSoundSlot(page, address) && ReadFirstID(data).GetHashCode() != key &&
                    this.GetReplacedVersions(address.PageID, _scan.ColID).Any(x => GetDocumentStarts(address.PageID, new BasePage(x.Buffer))
                        .Any(y => y.Address == address && y.ID.GetHashCode() == key));
            }
            catch (LiteException ex) when (StorageDamage.IsDamage(ex))
            {
                return false;
            }
        }

        /// <summary>
        /// Two damaged fields can make a page in the log look like one of the claiming collection: its collection number, or
        /// the page number of a page that another collection has with the same _ids. Only the first one may move it. The proof
        /// is a document that the version before does not have, because the claiming collection has it nowhere else, or that
        /// did not change since then. Without a proof the claiming collection keeps the version before.
        /// </summary>
        private bool IsFromOtherPage(uint pageID, BasePage page, uint colID, uint claimedColID)
        {
            if (_checksums.Enabled || !_logIndexMap.ContainsKey(pageID) || !this.CanBeCollection(colID)) return false;

            var before = this.GetReplacedVersions(pageID, claimedColID).Select(x => x.Buffer).FirstOrDefault();

            if (before == null) return false;

            var known = GetDocumentStarts(pageID, new BasePage(before)).ToDictionary(x => x.Address.Index, x => x.ID);
            var addresses = this.GetAddresses(colID);
            var strays = new List<PageAddress>();
            var unchanged = 0;

            foreach (var start in GetDocumentStarts(pageID, page).Where(x => !x.ID.IsNull))
            {
                var index = start.Address.Index;

                if (!known.TryGetValue(index, out var id) || !this.WereEqual(id, start.ID)) return false;

                if (IsSameBlock(page.Buffer, index, before, index)) unchanged++;

                if (!addresses.TryGetValue(start.ID, out var address))
                {
                    strays.Add(start.Address);
                    continue;
                }

                var other = this.ReadPage(address.PageID, out var pageInfo);

                this.EnsureAnswer(other, pageInfo);

                // Both collections can have the same document
                if (address.PageID != pageID && other.Ok && other.Value.PageType == PageType.Data &&
                    IsSameBlock(page.Buffer, index, other.Value.Buffer, address.Index)) unchanged--;
            }

            if (unchanged > 0) return false;

            // Deleted, or a document of the claiming collection: not one of this collection either way. When this
            // collection has no index at all, it does not exist, and nothing tells which documents it had.
            if (_collectionsIndexPages.ContainsKey(colID)) _strayDocuments.UnionWith(strays);

            return true;
        }

        /// <summary>
        /// Most damaged collection numbers name a page that never was a collection page. A dropped collection leaves an empty one.
        /// </summary>
        private bool CanBeCollection(uint colID)
        {
            if (_collectionsIndexPages.ContainsKey(colID)) return true;

            var positions = new List<(Stream Stream, long Position)> { (_dataStream, BasePage.GetPagePosition(colID)) };

            if (_logIndexMap.TryGetValue(colID, out var last)) positions.Add((_logStream, last));
            if (_replacedVersions.TryGetValue(colID, out var versions)) positions.AddRange(versions.Select(x => (_logStream, x)));

            var bytes = new byte[PAGE_SIZE];

            foreach (var item in positions)
            {
                item.Stream.Position = item.Position;

                if (item.Stream.ReadFully(bytes, 0, PAGE_SIZE) != PAGE_SIZE) continue;

                var page = new BufferSlice(bytes, 0, PAGE_SIZE);
                var type = (PageType)page.ReadByte(BasePage.P_PAGE_TYPE);

                if (page.ReadUInt32(BasePage.P_PAGE_ID) == colID && (type == PageType.Collection || type == PageType.Empty)) return true;
            }

            return false;
        }

        private SortedDictionary<BsonValue, PageAddress> GetAddresses(uint colID)
        {
            if (_addresses.TryGetValue(colID, out var addresses)) return addresses;

            _addresses[colID] = addresses = new SortedDictionary<BsonValue, PageAddress>(this.SourceCollation);

            if (_collectionsIndexPages.TryGetValue(colID, out var indexPages))
            {
                foreach (var entry in indexPages.SelectMany(x => this.ReadPrimaryKeys(x))) addresses[entry.Key] = entry.Value;
            }

            return addresses;
        }

        private static bool IsSameBlock(BufferSlice page, byte index, BufferSlice other, byte otherIndex)
        {
            int position = page.ReadUInt16(BasePage.CalcPositionAddr(index)), length = page.ReadUInt16(BasePage.CalcLengthAddr(index));
            int otherPosition = other.ReadUInt16(BasePage.CalcPositionAddr(otherIndex));

            return otherPosition != 0 && length == other.ReadUInt16(BasePage.CalcLengthAddr(otherIndex)) &&
                position + length <= PAGE_SIZE && otherPosition + length <= PAGE_SIZE &&
                page.Array.AsSpan(page.Offset + position, length).SequenceEqual(other.Array.AsSpan(other.Offset + otherPosition, length));
        }

        private bool IsPrevious(PageInfo version)
        {
            var previous = _replacedVersions.TryGetValue(version.PageID, out var versions) ? versions[versions.Count - 1] : -1;

            return previous == -1 ? version.Origin == FileOrigin.Data : version.Origin == FileOrigin.Log && version.Position == previous;
        }

        /// <summary>
        /// The version before the last one has the right block of this document when the commit of the last one did not
        /// change the document: a change always writes all of its pages.
        /// </summary>
        private bool WasUnchanged(PageAddress document, uint pageID)
        {
            return !_checksums.Enabled && _lastCommits.TryGetValue(pageID, out var commit) && !_committedPages.Contains((commit, document.PageID));
        }

        /// <summary>
        /// A damaged page ID in the log puts one page in the place of another. The document that the primary key has there
        /// is then in the version before it. Returns null when no version has it, or when it was deleted.
        /// </summary>
        private BsonDocument ReadReplacedDocument(DocumentScan scan, BsonValue id, PageAddress address)
        {
            if (!this.IsReplaced(address.PageID, scan.ColID)) return null;

            var reports = _errors.Count;

            foreach (var version in this.GetReplacedVersions(address.PageID, scan.ColID))
            {
                while (_errors.Count > reports) _errors.RemoveAt(_errors.Count - 1);

                if (version.Buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0) return null;

                var pageInfo = version.PageInfo;

                try
                {
                    var doc = this.ReadDocument(scan.Collection, scan.ColID, version.Buffer, address, ref pageInfo, out var extend);

                    if (extend || !this.WereEqual(doc["_id"], id)) continue;

                    EnsureValidID(doc["_id"]);

                    this.HandleError($"Document {id} at {address} is kept from an older version of its page: the last one in the log holds another page", pageInfo);

                    return doc;
                }
                catch (Exception ex) when (StorageDamage.IsDamage(ex))
                {
                    // An older one can be intact
                }
            }

            while (_errors.Count > reports) _errors.RemoveAt(_errors.Count - 1);

            return null;
        }

        /// <summary>
        /// Old releases left keys of deleted documents (#2417), but took them out of the order of the index. A key that both
        /// neighbors still link to belongs to a document that its page lost.
        /// </summary>
        private bool IsLinkedKey(uint indexPageID, PageAddress dataBlock)
        {
            var result = this.ReadPage(indexPageID, out var pageInfo);

            this.EnsureAnswer(result, pageInfo);

            if (result.Fail) return false;

            var page = new IndexPage(result.Value.Buffer);

            for (var i = 0; i <= page.HighestIndex && i < byte.MaxValue; i++)
            {
                if (page.Buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) == 0) continue;

                try
                {
                    var node = page.GetIndexNode((byte)i);

                    if (node.Slot != PRIMARY_KEY_SLOT || node.DataBlock != dataBlock || _nodesInPrimarySlot.Contains(node.Position)) continue;

                    if (this.ReadNode(node.Prev[0])?.Next[0] == node.Position && this.ReadNode(node.Next[0])?.Prev[0] == node.Position) return true;
                }
                catch (LiteException)
                {
                    // ReadPrimaryKeys reports it
                }
            }

            return false;
        }

        private IndexNode ReadNode(PageAddress address)
        {
            var result = this.ReadPage(address.PageID, out var pageInfo);

            this.EnsureAnswer(result, pageInfo);

            return result.Ok && result.Value.PageType == PageType.Index ? new IndexPage(result.Value.Buffer).GetIndexNode(address.Index) : null;
        }
    }
}
