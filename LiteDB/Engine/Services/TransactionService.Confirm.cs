using System;

namespace LiteDB.Engine
{
    internal partial class TransactionService
    {
        /// <summary>
        /// A failed commit of this transaction stopped the engine: who catches the failure outside the locks
        /// finishes the stop (<see cref="EngineState.CompleteStop"/>).
        /// </summary>
        internal bool OwnsStop { get; private set; }

        /// <summary>
        /// Caller holds the header monitor. A commit that fails can leave its changes in the shared header: a
        /// dropped or created collection, a pragma, the free list. The next commit would write them, so the engine
        /// stops before the header is released, also when the failed write was removed from the log again.
        /// </summary>
        internal void PersistAndConfirm()
        {
            try
            {
                // persist all dirty page as commit mode (mark last page as IsConfirm)
                var count = this.PersistDirtyPages(true);

                // update wal-index (if any page was added into log disk)
                if (count > 0)
                {
#if DEBUG || TESTING
                    _disk.TestCrashPoint("wal-before-index-confirmation");
#endif
                    _walIndex.ConfirmTransaction(_transPages.TransactionID, _transPages.DirtyPages.Values, _headerPosition);
#if DEBUG || TESTING
                    _disk.TestCrashPoint("wal-after-index-confirmation");
#endif
                }
                _header.Allocations.Complete(_transPages);
            }
            catch (Exception ex)
            {
                this.OwnsStop = _disk.BeginStopAfterCommitFailure(ex);
                throw;
            }
        }
    }
}
