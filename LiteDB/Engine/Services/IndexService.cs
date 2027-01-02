using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Implement a Index service - Add/Remove index nodes on SkipList
    /// Based on: http://igoro.com/archive/skip-lists-are-fascinating/
    /// </summary>
    internal partial class IndexService
    {
        private readonly Snapshot _snapshot;
        private readonly Collation _collation;
        private readonly uint _maxItemsCount;

        public IndexService(Snapshot snapshot, Collation collation, uint maxItemsCount)
        {
            _snapshot = snapshot;
            _collation = collation;
            _maxItemsCount = maxItemsCount;
        }

        public Collation Collation => _collation;
        internal uint MaxItemsCount => _maxItemsCount;
        internal ulong MaxTraversalItemsCount => (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;
        public void Safepoint() => _snapshot.Safepoint();

        /// <summary>
        /// Set for a scan of a write snapshot over an index that can hold several nodes of one document. The consumer
        /// may delete or re-key the returned document before the scan continues, which removes all its nodes here.
        /// </summary>
        internal bool StepOverDocument { get; set; }

        /// <summary>
        /// Address where a scan continues after it returned this node. Must be read before the node is returned: with
        /// <see cref="StepOverDocument"/> it never belongs to the returned document, so changing that document keeps it valid.
        /// Empty when the next key is past the end of the scan: IN seeks every value, so looking further is quadratic.
        /// </summary>
        internal PageAddress GetFollowing(IndexNode node, int order, Func<BsonValue, bool> isPastEnd = null)
        {
            var next = node.GetNextPrev(0, order);

            if (!this.StepOverDocument) return next;

            var counter = 0ul;

            while (!next.IsEmpty)
            {
                ENSURE(counter++ < this.MaxTraversalItemsCount, "Detected loop in GetFollowing({0})", node.Position);

                var other = this.GetLinkedNode(next);

                if (isPastEnd != null && isPastEnd(other.Key)) return PageAddress.Empty;

                // head/tail have no document
                if (other.DataBlock != node.DataBlock) break;

                next = other.GetNextPrev(0, order);
            }

            return next;
        }

        /// <summary>
        /// Create a new index and returns head page address (skip list)
        /// </summary>
        public CollectionIndex CreateIndex(string name, string expr, bool unique)
        {
            // get how many bytes needed for each head/tail (both has same size)
            var bytesLength = IndexNode.GetNodeLength(MAX_LEVEL_LENGTH, BsonValue.MinValue, out var keyLength);

            // get a new empty page (each index contains its own linked nodes)
            var indexPage = _snapshot.NewPage<IndexPage>();

            // create index ref
            var index = _snapshot.CollectionPage.InsertCollectionIndex(name, expr, unique);

            // insert head/tail nodes
            var head = indexPage.InsertIndexNode(index.Slot, MAX_LEVEL_LENGTH, BsonValue.MinValue, PageAddress.Empty, bytesLength);
            var tail = indexPage.InsertIndexNode(index.Slot, MAX_LEVEL_LENGTH, BsonValue.MaxValue, PageAddress.Empty, bytesLength);

            // link head-to-tail with double link list in first level
            head.SetNext(0, tail.Position);
            tail.SetPrev(0, head.Position);

            // add this new page in free list (slot 0)
            index.FreeIndexPageList = indexPage.PageID;
            indexPage.PageListSlot = 0;

            index.Head = head.Position;
            index.Tail = tail.Position;

            return index;
        }

        /// <summary>
        /// Insert a new node index inside an collection index. Flip coin to know level
        /// </summary>
        public IndexNode AddNode(CollectionIndex index, BsonValue key, PageAddress dataBlock, IndexNode last)
        {
            // do not accept Min/Max value as index key (only head/tail can have this value)
            if (key.IsMaxValue || key.IsMinValue)
            {
                throw LiteException.InvalidIndexKey($"BsonValue MaxValue/MinValue are not supported as index key");
            }

            _snapshot.CheckVectorVersion(key);

            // random level (flip coin mode) - return number between 1-32
            var levels = this.Flip();

            // call AddNode with key value
            return this.AddNode(index, key, dataBlock, levels, last);
        }

        /// <summary>
        /// Insert a new node index inside an collection index.
        /// </summary>
        private IndexNode AddNode(
            CollectionIndex index,
            BsonValue key,
            PageAddress dataBlock,
            byte insertLevels,
            IndexNode last)
        {
            // get a free index page for head note
            var bytesLength = IndexNode.GetNodeLength(insertLevels, key, out var keyLength);

            // test for index key maxlength
            if (keyLength > MAX_INDEX_KEY_LENGTH) throw LiteException.InvalidIndexKey($"Index key must be less than {MAX_INDEX_KEY_LENGTH} bytes.");

            var indexPage = _snapshot.GetFreeIndexPage(bytesLength, ref index.FreeIndexPageList);

            // create node in buffer
            var node = indexPage.InsertIndexNode(index.Slot, insertLevels, key, dataBlock, bytesLength);

            // now, let's link my index node on right place
            var leftNode = this.GetEdgeCursor(index, Query.Ascending);
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            // scan from top left
            for (int currentLevel = MAX_LEVEL_LENGTH - 1; currentLevel >= 0; currentLevel--)
            {
                var right = leftNode.ReadLink(currentLevel, Query.Ascending);

                // while: scan from left to right
                while (right.IsEmpty == false && right != index.Tail)
                {
                    ENSURE(counter++ < maxItemsCount, "Detected loop in AddNode({0})", node.Position);

                    var rightNode = this.GetLinkedCursor(right);

                    // read next node to compare
                    var diff = rightNode.CompareKey(key, _collation);

                    if (diff == 0 && index.Unique) throw LiteException.IndexDuplicateKey(index.Name, key);

                    if (diff == 1) break; // stop going right

                    leftNode = rightNode;
                    right = rightNode.ReadLink(currentLevel, Query.Ascending);
                }

                if (currentLevel <= (insertLevels - 1)) // level == length
                {
                    // prev: immediately before new node
                    // node: new inserted node
                    // next: right node from prev (where left is pointing)

                    var prev = leftNode.Position;
                    var next = leftNode.ReadLink(currentLevel, Query.Ascending);

                    // if next is empty, use tail (last key)
                    if (next.IsEmpty) next = index.Tail;

                    // set new node pointer links with current level sibling
                    node.SetNext((byte)currentLevel, next);
                    node.SetPrev((byte)currentLevel, prev);

                    // fix sibling pointer to new node
                    leftNode.SetLink(currentLevel, Query.Ascending, node.Position);

                    var rightNode = this.GetLinkedCursor(next);

                    rightNode.CheckKey();

                    // mark right page as dirty (after change PrevID)
                    rightNode.SetLink(currentLevel, Query.Descending, node.Position);
                }
            }

            // if last node exists, create a single link list
            if (last != null)
            {
                ENSURE(last.NextNode == PageAddress.Empty, "last index node must point to null");

                // reload 'last' index node in case the IndexPage has gone through a defrag
                this.GetCheckedCursor(last.Position).SetNextNode(node.Position);
            }

            // fix page position in free list slot
            _snapshot.AddOrRemoveFreeIndexList(node.Page, ref index.FreeIndexPageList);

            return node;
        }


        /// <summary>
        /// Flip coin (skipped list): returns how many levels the node will have (starts in 1, max of INDEX_MAX_LEVELS)
        /// </summary>
        public byte Flip()
        {
            byte levels = 1;

            for (int R = Randomizer.Next(); (R & 1) == 1; R >>= 1)
            {
                levels++;
                if (levels == MAX_LEVEL_LENGTH) break;
            }

            return levels;
        }

        /// <summary>
        /// Get a node inside a page using PageAddress - Returns null if address IsEmpty
        /// </summary>
        public IndexNode GetNode(PageAddress address)
        {
            if (address.PageID == uint.MaxValue) return null;

            var indexPage = _snapshot.GetPage<IndexPage>(address.PageID);

            return indexPage.GetIndexNode(address.Index);
        }

        /// <summary>
        /// Get a node to compare or link in its page - Returns an empty cursor if address IsEmpty. The key is only
        /// decoded when it is compared
        /// </summary>
        private IndexNodeCursor GetCursor(PageAddress address)
        {
            if (address.PageID == uint.MaxValue) return default;

            var indexPage = _snapshot.GetPage<IndexPage>(address.PageID);

            return new IndexNodeCursor(indexPage, address.Index);
        }

        /// <summary>
        /// Get a node whose key is not compared. A key that cannot be decoded fails here, as in <see cref="GetNode"/>
        /// </summary>
        private IndexNodeCursor GetCheckedCursor(PageAddress address)
        {
            var cursor = this.GetCursor(address);

            if (cursor.IsEmpty == false) cursor.CheckKey();

            return cursor;
        }

        /// <summary>
        /// Gets all node list from passed nodeAddress (forward only)
        /// </summary>
        public IEnumerable<IndexNode> GetNodeList(PageAddress nodeAddress)
        {
            var node = this.GetNode(nodeAddress);
            var dataBlock = node?.DataBlock ?? PageAddress.Empty;
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            while (node != null)
            {
                ENSURE(counter++ < maxItemsCount, "Detected loop in GetNodeList({0})", nodeAddress);
                EnsureSameDocument(node, dataBlock);

                yield return node;

                node = this.GetNode(node.NextNode);
            }
        }

        /// <summary>
        /// Deletes all indexes nodes from pkNode
        /// </summary>
        public void DeleteAll(PageAddress pkAddress)
        {
            var node = this.GetNode(pkAddress);
            var dataBlock = node?.DataBlock ?? PageAddress.Empty;
            var indexes = _snapshot.CollectionPage.GetCollectionIndexesSlots();
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            while (node != null)
            {
                ENSURE(counter++ < maxItemsCount, "Detected loop in DeleteAll({0})", pkAddress);
                EnsureSameDocument(node, dataBlock);

                this.DeleteSingleNode(node, GetOwner(indexes, node));

                // move to next node
                node = this.GetNode(node.NextNode);
            }
        }

        /// <summary>
        /// Deletes all list of nodes in toDelete - fix single linked-list and return last non-delete node
        /// </summary>
        public IndexNode DeleteList(PageAddress pkAddress, HashSet<PageAddress> toDelete)
        {
            var last = this.GetLinkedNode(pkAddress);
            var node = this.GetNode(last.NextNode); // starts in first node after PK
            var indexes = _snapshot.CollectionPage.GetCollectionIndexesSlots();
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            while (node != null)
            {
                ENSURE(counter++ < maxItemsCount, "Detected loop in DeleteList({0})", pkAddress);
                EnsureSameDocument(node, last.DataBlock);

                if (toDelete != null && toDelete.Contains(node.Position))
                {
                    this.DeleteSingleNode(node, GetOwner(indexes, node));

                    // fix single-linked list from last non-delete delete
                    last.SetNextNode(node.NextNode);
                }
                else
                {
                    // last non-delete node to set "NextNode"
                    last = node;
                }

                // move to next node
                node = this.GetNode(node.NextNode);
            }

            return last;
        }

        /// <summary>
        /// Delete a single index node - fix tree double-linked list levels
        /// </summary>
        private void DeleteSingleNode(IndexNode node, CollectionIndex index)
        {
            for (int i = node.Levels - 1; i >= 0; i--)
            {
                var prev = node.Cursor.ReadLink(i, Query.Descending);
                var next = node.Cursor.ReadLink(i, Query.Ascending);

                // get previous and next nodes (between my deleted node)
                var prevNode = this.GetCheckedCursor(prev);
                var nextNode = this.GetCheckedCursor(next);

                if (prevNode.IsEmpty == false)
                {
                    prevNode.SetLink(i, Query.Ascending, next);
                }
                if (nextNode.IsEmpty == false)
                {
                    nextNode.SetLink(i, Query.Descending, prev);
                }
            }

            node.Page.DeleteIndexNode(node.Position.Index);

            _snapshot.AddOrRemoveFreeIndexList(node.Page, ref index.FreeIndexPageList);
        }

        /// <summary>
        /// Delete all index nodes from a specific collection index. Scan over all PK nodes, read all nodes list and remove
        /// </summary>
        public void DropIndex(CollectionIndex index)
        {
            var slot = index.Slot;
            var pkIndex = _snapshot.CollectionPage.PK;

            foreach(var pkNode in this.FindAll(pkIndex, Query.Ascending))
            {
                var next = pkNode.NextNode;
                var last = pkNode;
                var counter = 0ul;

                while (next != PageAddress.Empty)
                {
                    ENSURE(counter++ < this.MaxTraversalItemsCount, "Detected loop in DropIndex({0})", index.Name);

                    var node = this.GetLinkedNode(next);

                    if (node.Slot == slot)
                    {
                        // delete node from page (mark as dirty)
                        node.Page.DeleteIndexNode(node.Position.Index);
                        _snapshot.AddOrRemoveFreeIndexList(node.Page, ref index.FreeIndexPageList);

                        last.SetNextNode(node.NextNode);
                    }
                    else
                    {
                        last = node;
                    }

                    next = node.NextNode;
                }

                _snapshot.Safepoint();
            }

            // removing head/tail index nodes
            var headPage = this.GetEdge(index, Query.Ascending).Page;
            var tailPage = this.GetEdge(index, Query.Descending).Page;
            headPage.DeleteIndexNode(index.Head.Index);
            tailPage.DeleteIndexNode(index.Tail.Index);

            // Sentinels can be the last nodes on their pages. Reclaim those pages
            // before the collection forgets this index and its free-page list.
            this._snapshot.AddOrRemoveFreeIndexList(headPage, ref index.FreeIndexPageList);
            if (tailPage.PageID != headPage.PageID)
            {
                this._snapshot.AddOrRemoveFreeIndexList(tailPage, ref index.FreeIndexPageList);
            }
        }

        #region Find

        /// <summary>
        /// Return all index nodes from an index, or only those whose key matches
        /// </summary>
        public IEnumerable<IndexNode> FindAll(CollectionIndex index, int order, Func<BsonValue, bool> match = null)
        {
            var cur = this.GetEdge(index, order);
            var next = cur.GetNextPrev(0, order);
            var before = cur.Position;
            var checkLinks = _snapshot.HasUnprotectedLinks;
            var counter = 0ul;

            while (!next.IsEmpty)
            {
                // The consumer can change a document between two rows: the limit grows with the new pages, and the
                // scan can pass the old nodes of a document that it returns later and then its new nodes.
                ENSURE(counter++ < 2 * this.MaxTraversalItemsCount, "Detected loop in FindAll({0})", index.Name);

                cur = this.GetLinkedNode(next);

                if (checkLinks) EnsureLinkedBack(cur, before, order);
                before = cur.Position;

                // stop if node is head/tail
                if (cur.Key.IsMinValue || cur.Key.IsMaxValue)
                {
                    EnsureEnd(index, cur, order);
                    yield break;
                }

                if (match != null && !match(cur.Key))
                {
                    next = cur.GetNextPrev(0, order);
                    this.Safepoint();
                    continue;
                }

                // Callers may safepoint before resuming this iterator, so never
                // read the yielded page-backed node after the suspension point.
                next = this.GetFollowing(cur, order);
                yield return cur;
            }

            // A complete list stops at the head/tail node above
            ENSURE(false, "index '{0}' ends before its last node", index.Name);
        }

        /// <summary>
        /// Find first node that index match with value .
        /// If index are unique, return unique value - if index are not unique, return first found (can start, middle or end)
        /// If not found but sibling = true and key are not found, returns next value index node (if order = Asc) or prev node (if order = Desc)
        /// </summary>
        public IndexNode Find(CollectionIndex index, BsonValue value, bool sibling, int order, bool skipEqual = false)
        {
            var leftNode = this.GetEdgeCursor(index, order);
            var counter = 0ul;
            var maxItemsCount = (ulong)_maxItemsCount + _snapshot.AdditionalTraversalItemsCount;

            for (int level = MAX_LEVEL_LENGTH - 1; level >= 0; level--)
            {
                var right = leftNode.ReadLink(level, order);

                while (right.IsEmpty == false)
                {
                    ENSURE(counter++ < maxItemsCount, "Detected loop in Find({0}, {1})", index.Name, value);

                    var rightNode = this.GetLinkedCursor(right);

                    var diff = rightNode.CompareKey(value, _collation);

                    if (diff == order && (level > 0 || !sibling)) break; // go down one level

                    if (diff == order && level == 0 && sibling)
                    {
                        // is head/tail?
                        var node = new IndexNode(rightNode);

                        return (node.Key.IsMinValue || node.Key.IsMaxValue) ? null : node;
                    }

                    // Exclusive seeks traverse equal keys at every skip-list level.
                    if (diff == 0 && !skipEqual)
                    {
                        return new IndexNode(rightNode);
                    }

                    leftNode = rightNode;
                    right = rightNode.ReadLink(level, order);
                }
            }

            return null;
        }

        #endregion
    }
}
