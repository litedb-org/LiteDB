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

        // nodes of another index that has the slot of the primary key too, see CollectionPage.GetFreeSlot
        private readonly HashSet<PageAddress> _nodesInPrimarySlot = new HashSet<PageAddress>();

        /// <summary>The list of the nodes of a document starts with its primary key: every node that a list leads to is another one.</summary>
        private void FindNodesInPrimarySlot()
        {
            foreach (var pages in _collectionsIndexPages.Where(x => this.HasSharedPrimarySlot(x.Key)))
            {
                foreach (var pageID in pages.Value)
                {
                    var result = this.ReadPage(pageID, out var pageInfo);

                    this.EnsureAnswer(result, pageInfo);

                    if (result.Fail) continue; // ReadPrimaryKeys reports it

                    var page = new IndexPage(result.Value.Buffer);

                    for (var i = 0; i <= page.HighestIndex && i < byte.MaxValue; i++)
                    {
                        if (page.Buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) == 0) continue;

                        try
                        {
                            _nodesInPrimarySlot.Add(page.GetIndexNode((byte)i).NextNode);
                        }
                        catch (LiteException)
                        {
                            // ReadPrimaryKeys reports it
                        }
                    }
                }
            }
        }

        private bool HasSharedPrimarySlot(uint colID)
        {
            var result = this.ReadPage(colID, out var pageInfo);

            this.EnsureAnswer(result, pageInfo);

            try
            {
                return result.Ok && new CollectionPage(result.Value.Buffer).GetIndexesInPrimarySlot().Length > 0;
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                return false; // LoadIndexes reports it
            }
        }

        private uint GetOwner(BasePage page) => _correctedOwners.TryGetValue(page.PageID, out var colID) ? colID : page.ColID;

        /// <summary>
        /// A data page with a damaged collection number would put its documents into another collection. The primary
        /// keys tell the owner: the page moves when the collection it names lists nothing on it and another one lists
        /// every document that is there. Collections often use the same _ids, so one of them alone proves nothing.
        /// </summary>
        private void CorrectOwners()
        {
            var stored = new Dictionary<uint, uint>();
            var confirmed = new HashSet<uint>();
            var claims = new List<(uint ColID, BsonValue ID, PageAddress Address)>();
            var claimed = new Dictionary<(uint, PageAddress), BsonValue>();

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

                    // A page moves on the word of a trusted index page, but its other keys can be on this one
                    for (var i = foreign; i < claims.Count; i++) claimed[(claims[i].ColID, claims[i].Address)] = claims[i].ID;

                    if (!trusted) claims.RemoveRange(foreign, claims.Count - foreign);
                }
            }

            var refused = new HashSet<(uint, uint)>();

            foreach (var claim in claims)
            {
                var pageID = claim.Address.PageID;

                if (confirmed.Contains(pageID) || refused.Contains((claim.ColID, pageID))) continue;

                var page = this.ReadPage(pageID, out var claimedInfo);

                this.EnsureAnswer(page, claimedInfo);

                if (page.Fail || GetDocumentStarts(pageID, page.Value).Any(x => !x.ID.IsNull &&
                    !(claimed.TryGetValue((claim.ColID, x.Address), out var id) && this.WereEqual(x.ID, id))) ||
                    this.IsFromOtherPage(pageID, page.Value, stored[pageID], claim.ColID))
                {
                    refused.Add((claim.ColID, pageID));
                    continue;
                }

                if (!this.IsDocumentAt(claim.ColID, claim.ID, claim.Address, out var pageInfo)) continue;

                confirmed.Add(pageID);
                _correctedOwners[pageID] = claim.ColID;
                _collectionsDataPages[stored[pageID]].Remove(pageID);
                if (_collectionsDataPages[stored[pageID]].Count == 0) _collectionsDataPages.Remove(stored[pageID]);

                if (!_collectionsDataPages.TryGetValue(claim.ColID, out var pages)) _collectionsDataPages[claim.ColID] = pages = new List<uint>();

                pages.Add(pageID);

                this.HandleError($"Data page {pageID} belongs to collection page {claim.ColID}, not {stored[pageID]}", pageInfo);
            }

            _addresses.Clear();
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
                return this.WereEqual(this.ReadDocument("", colID, result.GetValue().Buffer, address, ref pageInfo, out var extend)["_id"], id) && !extend;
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

            // Pages that lost slots, or whose documents have other ids than the primary key lists there
            var doubtfulPages = new HashSet<uint>(scan.Lost.Keys.Select(x => x.PageID).Concat(_pagesWithLostSlots).Concat(scan.DoubtfulPages));
            var unconfirmed = new SortedSet<BsonValue>(scan.UnconfirmedIDs.Values, this.SourceCollation);

            foreach (var item in indexPages.SelectMany(x => this.ReadPrimaryKeys(x).Select(y => new { IndexPageID = x, Entry = y })))
            {
                var entry = item.Entry;
                var isKnown = scan.UniqueIDs.Contains(entry.Key) || scan.UnprovenIDs?.Contains(entry.Key) == true;

                // The document that is there now belongs to another place
                if (!isKnown && scan.UnconfirmedIDs.TryGetValue(entry.Value, out var other) && !scan.Rewritten.Contains(entry.Value) && scan.MovedIDs.Contains(other))
                {
                    var replaced = this.ReadReplacedDocument(scan, entry.Key, entry.Value);

                    if (replaced != null)
                    {
                        if (this.KeepMissedDocument(scan, replaced, entry.Key, entry.Value)) yield return replaced;
                        continue;
                    }
                }

                if (scan.Visited.Contains(entry.Value))
                {
                    // The scan knew only the address of what it could not read
                    if (!isKnown && scan.Lost.TryGetValue(entry.Value, out var error)) error.Message = $"Document {entry.Key} at {entry.Value} is lost: {error.Exception.Message}";
                    else if (!isKnown && !scan.Rewritten.Contains(entry.Value) && scan.UnconfirmedIDs.TryGetValue(entry.Value, out var id))
                    {
                        this.HandleError($"Document {id} at {entry.Value} is kept, but the primary key has another _id for it: {entry.Key}", new PageInfo { PageID = entry.Value.PageID, ColID = scan.ColID });
                    }

                    continue;
                }

                scan.Visited.Add(entry.Value);

                var doc = this.ReadMissedDocument(scan, entry.Key, entry.Value, isKnown || unconfirmed.Contains(entry.Key), out var isDeleted);

                var isLinked = isDeleted && !isKnown && this.IsLinkedKey(item.IndexPageID, entry.Value);

                if (isLinked) doc = this.ReadReplacedDocument(scan, entry.Key, entry.Value);

                // Old releases left keys of deleted documents (#2417). A page of another time has empty slots too.
                if (doc != null || !isDeleted || isKnown)
                {
                    // nothing is lost, or it is reported already
                }
                else if (doubtfulPages.Contains(entry.Value.PageID))
                {
                    this.HandleError($"Document {entry.Key} at {entry.Value} is lost: its page lost it, or holds the documents of another page", new PageInfo { PageID = entry.Value.PageID, ColID = scan.ColID });
                }
                else if (_logIndexMap.TryGetValue(item.IndexPageID, out var keyVersion) &&
                    (!_logIndexMap.TryGetValue(entry.Value.PageID, out var pageVersion) || pageVersion < keyVersion))
                {
                    this.HandleError($"Document {entry.Key} at {entry.Value} was deleted, or its page in the log is lost", new PageInfo { PageID = entry.Value.PageID, ColID = scan.ColID });
                }
                else if (isLinked)
                {
                    this.HandleError($"Document {entry.Key} at {entry.Value} is lost: its page does not have it", new PageInfo { PageID = entry.Value.PageID, ColID = scan.ColID });
                }

                if (doc == null) continue;

                if (isKnown)
                {
                    this.HandleError($"Document {entry.Key} at {entry.Value} is lost: another document has the same _id", new PageInfo { PageID = entry.Value.PageID, ColID = scan.ColID });
                    continue;
                }

                if (this.KeepMissedDocument(scan, doc, entry.Key, entry.Value)) yield return doc;
            }
        }

        /// <summary>The _id of the document can differ a little from its key, see WereEqual, and another document can have it.</summary>
        private bool KeepMissedDocument(DocumentScan scan, BsonDocument doc, BsonValue key, PageAddress address)
        {
            var id = doc["_id"];

            if (!this.AddID(scan, id, isConfirmed: this.SourceCollation.Compare(id, key) == 0))
            {
                this.HandleError($"Document {key} at {address} is lost: another document has its _id {id}", new PageInfo { PageID = address.PageID, ColID = scan.ColID });
                return false;
            }

            this.UseBlocks(scan, id, address);

            return true;
        }

        private void CompareUnconfirmedIDs(DocumentScan scan, List<uint> indexPages)
        {
            if (indexPages == null) return;

            var unconfirmed = new SortedSet<BsonValue>(scan.UnconfirmedIDs.Values, this.SourceCollation);
            scan.MovedIDs = new SortedSet<BsonValue>(this.SourceCollation);

            foreach (var entry in indexPages.SelectMany(x => this.ReadPrimaryKeys(x)))
            {
                var isUnconfirmed = scan.UnconfirmedIDs.TryGetValue(entry.Value, out var id);

                if (unconfirmed.Contains(entry.Key) && (!isUnconfirmed || !this.WereEqual(id, entry.Key))) scan.MovedIDs.Add(entry.Key);

                if (!isUnconfirmed) continue;

                if (this.WereEqual(id, entry.Key)) scan.Rewritten.Add(entry.Value);
                else scan.DoubtfulPages.Add(entry.Value.PageID);
            }
        }

        /// <summary>
        /// An update keeps the key when it equals the new _id, which can differ in the case of its letters. Released engines
        /// also rounded doubles, and read a missing field of a document as null.
        /// </summary>
        private bool WereEqual(BsonValue id, BsonValue key)
        {
            if (this.SourceCollation.Compare(id, key) == 0) return true;

            if (id.IsNumber && key.IsNumber)
            {
                return (IsFraction(id) || IsFraction(key)) && Math.Abs(id.AsDouble - key.AsDouble) <= Math.Abs(key.AsDouble) * 1e-12;
            }

            if (id.IsDocument && key.IsDocument)
            {
                return id.AsDocument.Keys.Union(key.AsDocument.Keys).All(x => this.WereEqual(id[x], key[x]));
            }

            return id.IsArray && key.IsArray && id.AsArray.Count == key.AsArray.Count &&
                Enumerable.Range(0, id.AsArray.Count).All(x => this.WereEqual(id[x], key[x]));

            bool IsFraction(BsonValue value) => value.IsDouble || value.IsDecimal;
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
            LiteException damage = null;
            var damaged = 0;

            for (var i = 0; i <= page.HighestIndex && i < byte.MaxValue; i++)
            {
                try
                {
                    if (page.Buffer.ReadUInt16(BasePage.CalcPositionAddr((byte)i)) == 0) continue;

                    var node = page.GetIndexNode((byte)i);

                    slots?.Add(node.Slot);

                    // head and tail have no document
                    if (node.Slot != PRIMARY_KEY_SLOT || node.DataBlock.IsEmpty || _nodesInPrimarySlot.Contains(node.Position)) continue;

                    keys.Add(new KeyValuePair<BsonValue, PageAddress>(node.Key, node.DataBlock));
                }
                catch (LiteException ex)
                {
                    damage ??= StorageDamage.Report(ex, $"Index node {new PageAddress(pageID, (byte)i)}");
                    damaged++;
                }
            }

            // Indexes are rebuilt from the documents, but such a node can be the only one that leads to a lost one
            if (slots != null && damaged > 0) this.ReportOnce($"{damaged} entries of the page could not be read. First: {damage.Message}", pageInfo);

            return keys;
        }

        private BsonDocument ReadMissedDocument(DocumentScan scan, BsonValue id, PageAddress address, bool isKept, out bool isDeleted)
        {
            var colID = scan.ColID;
            isDeleted = false;

            // The key tells what the page must hold, whatever page ID it stores
            var result = this.ReadPage(address.PageID, out var pageInfo, true);

            if (result.Ok && this.GetOwner(result.Value) != colID &&
                (result.Value.PageType == PageType.Data || _collections.ContainsValue(this.GetOwner(result.Value))))
            {
                var replaced = isKept ? null : this.ReadReplacedDocument(scan, id, address);

                if (replaced != null) return replaced;

                // Following the key would copy a document of that collection into this one
                this.HandleError($"Document {id} at {address} stays with collection page {this.GetOwner(result.Value)}, not {colID}", pageInfo);

                return null;
            }

            // The slot was emptied: the document was deleted and only its key is left (#2417). A blank page or one of another
            // kind says nothing about the document.
            if (result.Ok && result.Value.PageID == address.PageID &&
                (result.Value.PageType == PageType.Data || result.Value.PageType == PageType.Empty) &&
                result.Value.Buffer.ReadUInt16(BasePage.CalcPositionAddr(address.Index)) == 0 &&
                result.Value.Buffer.ReadUInt16(BasePage.CalcLengthAddr(address.Index)) == 0)
            {
                isDeleted = true;
                return null;
            }

            try
            {
                var doc = this.ReadDocument(scan.Collection, colID, result.GetValue().Buffer, address, ref pageInfo, out _);

                // An address can be damaged too, or its block can be in use by another document.
                ENSURE(this.WereEqual(doc["_id"], id), "The primary key leads to document {0}", doc["_id"]);
                EnsureValidID(doc["_id"]);

                // The flag of its first block can be the damage
                scan.Continuations.Remove(address);

                return doc;
            }
            catch (Exception ex) when (StorageDamage.IsDamage(ex))
            {
                var replaced = isKept ? null : this.ReadReplacedDocument(scan, id, address);

                if (replaced != null) return replaced;

                this.HandleError(new LiteException(LiteException.INVALID_DATAFILE_STATE, ex,
                    isKept ? "The primary key leads to document {0} at {1}, but a document with this _id is kept from another place: {2}" : "Document {0} at {1} is lost: {2}",
                    id, address, ex.Message), pageInfo);

                return null;
            }
        }
    }
}
