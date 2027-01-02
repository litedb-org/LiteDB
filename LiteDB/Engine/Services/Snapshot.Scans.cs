using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // Created by the first use: a snapshot that only reads needs none of them.
        private List<IndexScanPosition> _scans;
        private List<RemovedAddresses> _removals;
        private List<AddedDocuments> _additions;

        /// <summary>
        /// Keep the place of an index scan while its consumer has a row. In a write snapshot the consumer can delete or
        /// re-key any document meanwhile, also one that the scan has not reached: the place moves past removed nodes.
        /// </summary>
        internal IndexScanPosition OpenScan(CollectionIndex index, int order, PageAddress next)
        {
            var scan = new IndexScanPosition(_mode == LockMode.Write ? _scans ??= new List<IndexScanPosition>() : null, index, order) { Next = next };

            if (_mode == LockMode.Write) _scans.Add(scan);

            return scan;
        }

        /// <summary>
        /// Collect what is removed from now on, for results that keep addresses while the consumer has a row.
        /// </summary>
        internal RemovedAddresses TrackRemovals()
        {
            var removed = new RemovedAddresses(_mode == LockMode.Write ? _removals ??= new List<RemovedAddresses>() : null);

            if (_mode == LockMode.Write) _removals.Add(removed);

            return removed;
        }

        /// <summary>
        /// Collect the documents that are inserted from now on, for a query that must not return them: it would never
        /// end when each document it returns adds another one ahead of it.
        /// </summary>
        internal AddedDocuments TrackAdditions()
        {
            var added = new AddedDocuments(_additions ??= new List<AddedDocuments>());

            _additions.Add(added);

            return added;
        }

        internal void OnAddedDocument(PageAddress dataBlock)
        {
            if (_additions == null) return;
            foreach (var added in _additions) added.Add(dataBlock);
        }

        /// <summary>
        /// Must run before the node is deleted: its links are still those of the index.
        /// </summary>
        internal void OnRemovingNode(IndexNode node)
        {
            if (_scans == null) return;
            foreach (var scan in _scans) scan.OnRemovingNode(node);
        }

        internal void OnRemovingDocument(PageAddress dataBlock)
        {
            if (_removals == null) return;
            foreach (var removed in _removals) removed.Add(dataBlock);
        }

        /// <summary>
        /// The nodes of a dropped index disappear without being unlinked one by one: nothing can continue there.
        /// </summary>
        internal void OnDroppingIndex(CollectionIndex index)
        {
            if (_scans == null) return;
            foreach (var scan in _scans) scan.OnDroppingIndex(index);
        }
    }

    /// <summary>
    /// The node where an index scan continues. Holds only its address, never a node or page.
    /// </summary>
    internal sealed class IndexScanPosition : IDisposable
    {
        private readonly List<IndexScanPosition> _open;
        private readonly CollectionIndex _index;
        private readonly int _order;
        private PageAddress _next;
        private bool _dropped, _changed;

        /// <summary>
        /// True once after the index lost a node. The scan can then pass the new nodes of documents that it has already
        /// returned, again and again, so its limit against a damaged index counts from here.
        /// </summary>
        internal bool TakeChanged()
        {
            var changed = _changed;
            _changed = false;
            return changed;
        }

        internal IndexScanPosition(List<IndexScanPosition> open, CollectionIndex index, int order)
        {
            _open = open;
            _index = index;
            _order = order;
        }

        public PageAddress Next
        {
            get => _dropped ? throw LiteException.IndexNotFound(_index.Name) : _next;
            set => _next = value;
        }

        internal void OnRemovingNode(IndexNode node)
        {
            _changed = true;
            if (node.Position == _next) _next = node.GetNextPrev(0, _order);
        }

        internal void OnDroppingIndex(CollectionIndex index)
        {
            if (index.Slot == _index.Slot) _dropped = true;
        }

        public void Dispose() => _open?.Remove(this);
    }

    /// <summary>
    /// The data blocks of the documents that were inserted while a query was being read.
    /// </summary>
    internal sealed class AddedDocuments : IDisposable
    {
        private readonly List<AddedDocuments> _open;
        private HashSet<PageAddress> _addresses;

        internal AddedDocuments(List<AddedDocuments> open) => _open = open;

        internal void Add(PageAddress dataBlock) => (_addresses ??= new HashSet<PageAddress>()).Add(dataBlock);

        public bool Contains(PageAddress dataBlock) => _addresses != null && _addresses.Contains(dataBlock);

        public void Dispose() => _open.Remove(this);
    }

    /// <summary>
    /// Addresses of documents that were removed while a result was being read. A new document can
    /// have taken such an address, so it must not be loaded any more.
    /// </summary>
    internal sealed class RemovedAddresses : IDisposable
    {
        private readonly List<RemovedAddresses> _open;
        private HashSet<PageAddress> _addresses;

        internal RemovedAddresses(List<RemovedAddresses> open) => _open = open;

        internal void Add(PageAddress address) => (_addresses ??= new HashSet<PageAddress>()).Add(address);

        public bool Contains(PageAddress address) => _addresses != null && _addresses.Contains(address);

        public void Dispose() => _open?.Remove(this);
    }
}
