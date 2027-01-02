using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        private readonly List<IndexScanPosition> _scans = new List<IndexScanPosition>();
        private readonly List<RemovedAddresses> _removals = new List<RemovedAddresses>();

        /// <summary>
        /// Keep the place of an index scan while its consumer has a row. In a write snapshot the consumer can delete or
        /// re-key any document meanwhile, also one that the scan has not reached: the place moves past removed nodes.
        /// </summary>
        internal IndexScanPosition OpenScan(CollectionIndex index, int order, PageAddress next)
        {
            var scan = new IndexScanPosition(_mode == LockMode.Write ? _scans : null, index, order) { Next = next };

            if (_mode == LockMode.Write) _scans.Add(scan);

            return scan;
        }

        /// <summary>
        /// Collect what is removed from now on, for results that keep addresses while the consumer has a row.
        /// </summary>
        internal RemovedAddresses TrackRemovals()
        {
            var removed = new RemovedAddresses(_mode == LockMode.Write ? _removals : null);

            if (_mode == LockMode.Write) _removals.Add(removed);

            return removed;
        }

        /// <summary>
        /// Must run before the node is deleted: its links are still those of the index.
        /// </summary>
        internal void OnRemovingNode(IndexNode node)
        {
            foreach (var scan in _scans) scan.OnRemovingNode(node);
            foreach (var removed in _removals) removed.Add(node.Position, false);
        }

        internal void OnRemovingDocument(PageAddress dataBlock)
        {
            foreach (var removed in _removals) removed.Add(dataBlock, false);
        }

        /// <summary>
        /// The nodes of a dropped index disappear without being unlinked one by one: nothing can continue there.
        /// </summary>
        internal void OnDroppingIndex(CollectionIndex index)
        {
            foreach (var scan in _scans) scan.OnDroppingIndex(index);
        }

        internal void OnDroppingNode(PageAddress node)
        {
            foreach (var removed in _removals) removed.Add(node, true);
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
        private bool _dropped;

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
            if (node.Position == _next) _next = node.GetNextPrev(0, _order);
        }

        internal void OnDroppingIndex(CollectionIndex index)
        {
            if (index.Slot == _index.Slot) _dropped = true;
        }

        public void Dispose() => _open?.Remove(this);
    }

    /// <summary>
    /// Addresses of documents and index nodes that were removed while a result was being read. A new document can
    /// have taken such an address, so it must not be loaded any more.
    /// </summary>
    internal sealed class RemovedAddresses : IDisposable
    {
        private readonly List<RemovedAddresses> _open;
        private Dictionary<PageAddress, bool> _addresses;

        internal RemovedAddresses(List<RemovedAddresses> open) => _open = open;

        internal void Add(PageAddress address, bool dropped) =>
            (_addresses ??= new Dictionary<PageAddress, bool>())[address] = dropped;

        public bool Contains(PageAddress address)
        {
            if (_addresses == null || !_addresses.TryGetValue(address, out var dropped)) return false;
            if (dropped) throw new LiteException(0, "The index of this query was dropped before all its results were read.");
            return true;
        }

        public void Dispose() => _open?.Remove(this);
    }
}
