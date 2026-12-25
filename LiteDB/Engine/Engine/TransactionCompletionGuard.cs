using System;
using System.Linq;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Get the calling thread's transaction for Commit/Rollback. Only Commit rejects a foreign thread:
        /// Rollback runs in catch/finally blocks, where throwing would replace the caller's real error.
        /// The caller leaves a transaction it gets with <see cref="TransactionMonitor.ExitCall"/>.
        /// </summary>
        private TransactionService GetTransactionForCompletion(bool commit)
        {
            TransactionService transaction;
            var state = Volatile.Read(ref _state);
#if TESTING
            AfterStateRead?.Invoke();
#endif
            try { transaction = _monitor.EnterTransaction(false, false, out _); }
            catch (Exception ex) when (state.ClosedCallError(ex) != null) { throw state.ClosedCallError(ex) ?? ex; }

            // A failed operation already rolled back this thread's own explicit transaction, so an
            // empty thread slot is expected here and says nothing about the other threads.
            var abortedHere = _monitor.ConsumeExplicitAbort();

            if (TransactionContext.For(this) == null && commit && transaction == null && !abortedHere && _monitor.Transactions.Any(candidate =>
                ReferenceEquals(candidate.FacadeOwner, _monitor.Owner) && candidate.Lease.Kind == TransactionOwnerKind.Legacy && candidate.ExplicitTransaction && candidate.State == TransactionState.Active &&
                candidate.OwnerThread != Thread.CurrentThread))
            {
                Reachability.Sometimes("refusal:explicit-commit-foreign-thread");
                throw new LiteException(0, "No transaction belongs to this thread, but an explicit transaction is open on another thread. " +
                    "BeginTrans, writes, Commit and Rollback must run synchronously on the same thread; do not await inside the transaction.");
            }
            return transaction;
        }
    }
}
