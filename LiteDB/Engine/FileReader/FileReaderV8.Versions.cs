using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        // positions in the log of the committed versions that a later one replaced, oldest first
        private readonly Dictionary<uint, List<long>> _replacedVersions = new Dictionary<uint, List<long>>();

        private void UseLogPage(PagePosition page)
        {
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

                if (stream.ReadFully(buffer.Array, 0, PAGE_SIZE) == PAGE_SIZE && buffer.ReadUInt32(BasePage.P_PAGE_ID) == pageID &&
                    buffer.ReadByte(BasePage.P_PAGE_TYPE) == (byte)PageType.Data && buffer.ReadUInt32(BasePage.P_COL_ID) == colID)
                {
                    yield return (buffer, pageInfo);
                }
            }
        }

        /// <summary>
        /// A damaged page ID in the log puts one page in the place of another. The document that the primary key has there
        /// is then in the version before it. Returns null when no version has it, or when it was deleted.
        /// </summary>
        private BsonDocument ReadReplacedDocument(DocumentScan scan, BsonValue id, PageAddress address)
        {
            foreach (var version in this.GetReplacedVersions(address.PageID, scan.ColID))
            {
                if (version.Buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0) return null;

                var pageInfo = version.PageInfo;

                try
                {
                    var doc = this.ReadDocument(scan.Collection, scan.ColID, version.Buffer, address, ref pageInfo, out var extend);

                    if (extend || !this.WereEqual(doc["_id"], id)) continue;

                    this.HandleError($"Document {id} at {address} is kept from an older version of its page: the last one in the log holds something else", pageInfo);

                    return doc;
                }
                catch (Exception ex) when (StorageDamage.IsDamage(ex))
                {
                    // An older one can be intact
                }
            }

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
