using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // Open queries that read this write snapshot. The lock also keeps a result that is disposed on another
        // thread from closing its pipeline while a change on the owner thread reads from it.
        // The owner thread creates it with the first such query and is the only one to add queries or change rows.
        private List<OpenRows> _openRows;

        /// <summary>
        /// Moves when a document of this snapshot is going to change, or an index is dropped
        /// </summary>
        internal int Changes { get; private set; }

#if DEBUG || TESTING
        internal int OpenRowsCount => _openRows?.Count ?? 0;
#endif

        internal void AddOpenRows(OpenRows rows)
        {
            _openRows ??= new List<OpenRows>();

            lock (_openRows) _openRows.Add(rows);
        }

        internal void RemoveOpenRows(OpenRows rows)
        {
            lock (_openRows) _openRows.Remove(rows);
        }

        /// <summary>
        /// Must be called before a document of this snapshot is updated. May reach a safepoint: hold no page across it.
        /// </summary>
        internal void BeforeUpdate(PageAddress dataBlock, BsonDocument document) => this.BeforeChange(dataBlock, document);

        /// <summary>
        /// Must be called before a document of this snapshot is deleted. May reach a safepoint: hold no page across it.
        /// </summary>
        internal void BeforeDelete(PageAddress dataBlock) => this.BeforeChange(dataBlock, null);

        /// <summary>
        /// Must be called before a document is added or an index is dropped. May reach a safepoint: hold no page across it.
        /// </summary>
        internal void BeforeInsertOrDropIndex() => this.BeforeChange(PageAddress.Empty, null);

        private void BeforeChange(PageAddress dataBlock, BsonDocument document)
        {
            unchecked { this.Changes++; }

            if (_openRows == null) return;

            lock (_openRows)
            {
                foreach (var rows in _openRows) rows.BeforeChange(dataBlock, document);
            }
        }
    }
}
