using System;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB
{
    internal sealed partial class LiteTransaction
    {
        // Database close owns rollback once it reaches this handle (or waits for its call).
        // Cleanup is idempotent across that handoff; a close that never got here leaves an
        // idle handle that its own disposal still rolls back.
        // Normal overlapping/reentrant user operations remain invalid.
        private bool EnterCleanup()
        {
            if (_shared != null) Client.Shared.TransactionHolderContext.Validate();
            using (UninterruptedLock.Enter(_gate))
            {
                if (_disposed || State != LiteTransactionState.Active) return false;
                if (_executing != null)
                {
                    if (_closing) return false;
                    throw new InvalidOperationException("Overlapping transaction disposal is not supported.");
                }
                _executing = Thread.CurrentThread;
                return true;
            }
        }

        public void Dispose()
        {
            using (UninterruptedLock.Enter(_gate))
                if (State != LiteTransactionState.Active) { _disposed = true; return; }
            if (!EnterCleanup()) return;
            // A refused call, or one beside it, leaves the handle active: its error can be on its way out of the using block (#2803).
            var first = _failures.Current;
            try { if (EnterCleanupStorage()) { EnterShared(); DisposeCore(); } }
            catch (Exception error)
            {
                try { Abort(error); }
                finally { Exit(first ?? error); }
                if (first == null) throw;
                first.Attach("LiteDB.TransactionCleanupError", error);
                return;
            }
            Exit(first);
        }

        /// <summary>The error of the last call on this thread, of this handle or beside it, that left the handle active.</summary>
        internal Exception Refused => State == LiteTransactionState.Active ? _failures.Current : null;

        /// <summary>
        /// Close on behalf of the owning database: refuse new calls, wait for an executing call
        /// of another thread to return, then roll back an active transaction.
        /// </summary>
        internal void CloseForDatabase()
        {
            using (UninterruptedLock.Enter(_gate))
            {
                _closing = true;
                UninterruptedLock.WaitUntil(_gate, () => _executing == null);
                if (_disposed) return;
                _executing = Thread.CurrentThread;
            }
            try { if (EnterCleanupStorage()) { EnterShared(); DisposeCore(); } }
            catch (Exception error) { try { Abort(error); } finally { Exit(error); } throw; }
            Exit();
        }

        private void DisposeCore()
        {
            try { if (State == LiteTransactionState.Active) RollbackCore(onlyIfActive: true); }
            finally { using (UninterruptedLock.Enter(_gate)) _disposed = true; }
        }
    }
}
