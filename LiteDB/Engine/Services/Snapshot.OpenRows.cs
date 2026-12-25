using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // Open queries that read this write snapshot. The lock also keeps a result that is disposed on another
        // thread from closing its pipeline while a change on the owner thread reads from it.
        private readonly List<OpenRows> _openRows = new List<OpenRows>();

#if DEBUG || TESTING
        internal int OpenRowsCount { get { lock (_openRows) return _openRows.Count; } }
#endif

        internal void AddOpenRows(OpenRows rows)
        {
            lock (_openRows) _openRows.Add(rows);
        }

        internal void RemoveOpenRows(OpenRows rows)
        {
            lock (_openRows) _openRows.Remove(rows);
        }

        /// <summary>
        /// Must be called before a document of this snapshot is updated. May reach a safepoint: hold no page across it.
        /// </summary>
        internal void BeforeUpdate(PageAddress dataBlock) => this.BeforeChange(dataBlock, false);

        /// <summary>
        /// Must be called before a document of this snapshot is deleted. May reach a safepoint: hold no page across it.
        /// </summary>
        internal void BeforeDelete(PageAddress dataBlock) => this.BeforeChange(dataBlock, true);

        /// <summary>
        /// Must be called before a document is added or an index is dropped. May reach a safepoint: hold no page across it.
        /// </summary>
        internal void BeforeInsertOrDropIndex() => this.BeforeChange(PageAddress.Empty, false);

        private void BeforeChange(PageAddress dataBlock, bool deleted)
        {
            lock (_openRows)
            {
                foreach (var rows in _openRows) rows.BeforeChange(dataBlock, deleted);
            }
        }
    }
}
