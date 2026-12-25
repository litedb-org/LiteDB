using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class FileReaderV8
    {
        private const byte PRIMARY_KEY_SLOT = 0; // the _id index is always the first index of a collection

        private readonly Dictionary<uint, List<uint>> _collectionsIndexPages = new Dictionary<uint, List<uint>>();

        // data pages that belong to another collection than they say
        private readonly Dictionary<uint, uint> _correctedOwners = new Dictionary<uint, uint>();

        private uint GetOwner(BasePage page) => _correctedOwners.TryGetValue(page.PageID, out var colID) ? colID : page.ColID;

        /// <summary>
        /// A data page with a damaged collection number would put its documents into another collection. The primary
        /// keys tell the owner: the page moves when the collection it names lists nothing on it and another one lists a
        /// document that is there.
        /// </summary>
        private void CorrectOwners()
        {
            var stored = new Dictionary<uint, uint>();
            var confirmed = new HashSet<uint>();
            var claims = new List<(uint ColID, BsonValue ID, PageAddress Address)>();

            foreach (var pages in _collectionsDataPages)
            {
                foreach (var pageID in pages.Value) stored[pageID] = pages.Key;
            }

            foreach (var pages in _collectionsIndexPages)
            {
                var sentinels = this.GetSentinelPages(pages.Key);

                foreach (var indexPage in pages.Value)
                {
                    // The collection number of the index page itself can be the damaged one
                    var trusted = sentinels.Contains(indexPage);
                    var foreign = claims.Count;

                    foreach (var entry in this.ReadPrimaryKeys(indexPage))
                    {
                        if (!stored.TryGetValue(entry.Value.PageID, out var colID)) continue;

                        if (colID != pages.Key) claims.Add((pages.Key, entry.Key, entry.Value));
                        else
                        {
                            confirmed.Add(entry.Value.PageID);
                            trusted = true;
                        }
                    }

                    if (!trusted) claims.RemoveRange(foreign, claims.Count - foreign);
                }
            }

            foreach (var claim in claims)
            {
                var pageID = claim.Address.PageID;

                if (confirmed.Contains(pageID) || !this.IsDocumentAt(claim.ColID, claim.ID, claim.Address, out var pageInfo)) continue;

                confirmed.Add(pageID);
                _correctedOwners[pageID] = claim.ColID;
                _collectionsDataPages[stored[pageID]].Remove(pageID);
                if (_collectionsDataPages[stored[pageID]].Count == 0) _collectionsDataPages.Remove(stored[pageID]);

                if (!_collectionsDataPages.TryGetValue(claim.ColID, out var pages)) _collectionsDataPages[claim.ColID] = pages = new List<uint>();

                pages.Add(pageID);

                this.HandleError($"Data page {pageID} belongs to collection page {claim.ColID}, not {stored[pageID]}", pageInfo);
            }
        }

        /// <summary>The index pages that the collection page itself links to.</summary>
        private HashSet<uint> GetSentinelPages(uint colID)
        {
            var pages = new HashSet<uint>();
            var result = this.ReadPage(colID, out var pageInfo);

            if (result.Fail)
            {
                // LoadIndexes reports a damaged collection page
                if (!StorageDamage.IsDamage(result.Exception)) this.HandleError(result.Exception, pageInfo);
                return pages;
            }

            try
            {
                foreach (var index in new CollectionPage(result.Value.Buffer).GetCollectionIndexes())
                {
                    pages.Add(index.Head.PageID);
                    pages.Add(index.Tail.PageID);
                }
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                // LoadIndexes reports a damaged collection page
            }

            return pages;
        }

        private bool IsDocumentAt(uint colID, BsonValue id, PageAddress address, out PageInfo pageInfo)
        {
            var result = this.ReadPage(address.PageID, out pageInfo);

            try
            {
                return this.ReadDocument("", colID, result.GetValue().Buffer, address, ref pageInfo, out var extend)["_id"] == id && !extend;
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                return false;
            }
        }

        /// <summary>
        /// The scan of the data pages finds documents by the page type, the slot count and the block flags. When one of
        /// them is damaged it passes whole documents without an error. The primary key still lists every document with
        /// its address: read what the scan did not reach, and report what cannot be read.
        /// </summary>
        private IEnumerable<BsonDocument> GetMissedDocuments(DocumentScan scan)
        {
            if (!_collectionsIndexPages.TryGetValue(scan.ColID, out var indexPages)) yield break;

            foreach (var entry in indexPages.SelectMany(x => this.ReadPrimaryKeys(x)))
            {
                var isKnown = scan.UniqueIDs.Contains(entry.Key);

                if (scan.Visited.Contains(entry.Value))
                {
                    // The scan knew only the address of what it could not read
                    if (!isKnown && scan.Lost.TryGetValue(entry.Value, out var error)) error.Message = $"Document {entry.Key} at {entry.Value} is lost: {error.Exception.Message}";
                    else if (!isKnown && scan.UnconfirmedIDs.TryGetValue(entry.Value, out var id) && !WereEqual(id, entry.Key))
                    {
                        this.HandleError($"Document {id} at {entry.Value} is kept, but the primary key has another _id for it: {entry.Key}", new PageInfo { PageID = entry.Value.PageID, ColID = scan.ColID });
                    }

                    continue;
                }

                scan.Visited.Add(entry.Value);

                var doc = this.ReadMissedDocument(scan.Collection, scan.ColID, entry.Key, entry.Value);

                if (doc == null) continue;

                if (isKnown)
                {
                    this.HandleError($"Document {entry.Key} at {entry.Value} is lost: another document has the same _id", new PageInfo { PageID = entry.Value.PageID, ColID = scan.ColID });
                    continue;
                }

                this.AddID(scan, entry.Key, isConfirmed: true);
                this.UseBlocks(scan, entry.Key, entry.Value);

                yield return doc;
            }
        }

        /// <summary>
        /// Released engines kept the key of an updated document when their comparison found it equal to the new _id. They
        /// rounded doubles, and read a missing field of a document as null.
        /// </summary>
        private static bool WereEqual(BsonValue id, BsonValue key)
        {
            if (id.IsNumber && key.IsNumber) return Math.Abs(id.AsDouble - key.AsDouble) <= Math.Abs(key.AsDouble) * 1e-12;

            return (id.IsDocument && key.IsDocument) || (id.IsArray && key.IsArray);
        }

        /// <summary>
        /// Read the primary key nodes of an index page. With <paramref name="slots"/>, collect the indexes that have nodes
        /// here and report the nodes that cannot be read.
        /// </summary>
        private List<KeyValuePair<BsonValue, PageAddress>> ReadPrimaryKeys(uint pageID, HashSet<byte> slots = null)
        {
            var keys = new List<KeyValuePair<BsonValue, PageAddress>>();
            var result = this.ReadPage(pageID, out var pageInfo);

            if (result.Fail)
            {
                this.HandleError(result.Exception, pageInfo);
                return keys;
            }

            var page = new IndexPage(result.Value.Buffer);

            for (var i = 0; i <= page.HighestIndex && i < byte.MaxValue; i++)
            {
                try
                {
                    if (page.Buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) == 0) continue;

                    var node = page.GetIndexNode((byte)i);

                    slots?.Add(node.Slot);

                    // head and tail have no document
                    if (node.Slot != PRIMARY_KEY_SLOT || node.DataBlock.IsEmpty) continue;

                    keys.Add(new KeyValuePair<BsonValue, PageAddress>(node.Key, node.DataBlock));
                }
                catch (LiteException ex)
                {
                    // Indexes are rebuilt from the documents, but this node can be the only one that leads to a lost one
                    if (slots != null) this.HandleError(StorageDamage.Report(ex, $"Index node {new PageAddress(pageID, (byte)i)}"), pageInfo);
                }
            }

            return keys;
        }

        private BsonDocument ReadMissedDocument(string collection, uint colID, BsonValue id, PageAddress address)
        {
            // The key tells what the page must hold, whatever page ID it stores
            var result = this.ReadPage(address.PageID, out var pageInfo, true);

            if (result.Ok && this.GetOwner(result.Value) != colID &&
                (result.Value.PageType == PageType.Data || _collections.ContainsValue(this.GetOwner(result.Value))))
            {
                // Following the key would copy a document of that collection into this one
                this.HandleError($"Document {id} at {address} stays with collection page {this.GetOwner(result.Value)}, not {colID}", pageInfo);

                return null;
            }

            // The slot was emptied: the document was deleted and only its key is left (#2417)
            if (result.Ok &&
                result.Value.Buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0 &&
                result.Value.Buffer.ReadUInt16(BasePage.CalcLengthAddr(address.Index)) == 0) return null;

            try
            {
                var doc = this.ReadDocument(collection, colID, result.GetValue().Buffer, address, ref pageInfo, out _);

                // An address can be damaged too, or its block can be in use by another document.
                ENSURE(doc["_id"] == id, "The primary key leads to document {0}", doc["_id"]);

                return doc;
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                this.HandleError(new LiteException(LiteException.INVALID_DATAFILE_STATE, ex,
                    "Document {0} at {1} is lost: {2}", id, address, ex.Message), pageInfo);

                return null;
            }
        }
    }
}
