using System;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class TransactionMonitor
    {
        /// <summary>
        /// As <see cref="GetTransaction"/>, for a public call: the transaction cannot be ended by another
        /// thread before the call leaves it with <see cref="ExitCall"/>, also when this facade or the
        /// engine is disposed meanwhile. Between its calls a transaction belongs to nobody and a Dispose
        /// on any thread ends it.
        /// </summary>
        internal TransactionService EnterTransaction(bool create, bool queryOnly, out bool isNew)
        {
            var transaction = this.FindOrCreate(create, queryOnly, out isNew);
            // A new transaction already counts the call that creates it.
            if (transaction != null && !isNew && !transaction.TryEnterCall()) throw LiteException.CallCutOff();
            return transaction;
        }

        /// <summary>
        /// A call that entered a transaction is done with it. If the transaction was cut off meanwhile,
        /// its last call rolls it back and returns its lease.
        /// </summary>
        internal void ExitCall(TransactionService transaction)
        {
            if (transaction.LeaveCall()) this.EndCutOff(transaction);
        }

        /// <summary>
        /// This facade closes, but its handles have running calls to wait for. End its ordinary
        /// transactions before that wait: nobody can complete them any more, and a handle call that waits
        /// for a lock of one would keep Dispose, and every facade that needs that lock, until its timeout.
        /// No new one may start: it could block a handle call again, and a thread that has forgotten its
        /// ended transaction would save part of it as separate writes.
        /// </summary>
        internal void EndOrdinaryTransactions()
        {
            Volatile.Write(ref _ordinaryEnded, true);
            foreach (var transaction in _transactions.Snapshot())
            {
                if (transaction.Lease.Kind == TransactionOwnerKind.Legacy &&
                    ReferenceEquals(transaction.FacadeOwner, _owner) && transaction.CutOff()) this.EndCutOff(transaction);
            }
        }

        private bool _ordinaryEnded;

        private void ThrowIfOrdinaryEnded()
        {
            if (Volatile.Read(ref _ordinaryEnded)) throw LiteException.EngineDisposed();
        }

        private void EndCutOff(TransactionService transaction)
        {
            try
            {
                this.EndTransaction(transaction);
            }
            // A closed engine only drops what the transaction still held.
            catch (Exception ex) when (_transactions.Closed)
            {
                LOG($"ending a transaction of a closed engine failed: {ex.Message}", "ERROR");
            }
            catch (Exception ex)
            {
                _disk.StopAfterRollbackFailure(ex);
                throw;
            }
            if (_transactions.Closed) _disk.DisposeIdleCache();
        }

        /// <summary>
        /// End a transaction that was cut off and has no running call. Any thread can do it: collection
        /// locks and leases know their owner.
        /// </summary>
        private void EndTransaction(TransactionService transaction)
        {
            try
            {
                // A closed engine writes nothing: disposing releases what the transaction holds.
                if (transaction.State == TransactionState.Active && !_transactions.Closed) transaction.Rollback();
            }
            finally
            {
                try
                {
                    this.RemoveTransaction(transaction);
                }
                finally
                {
                    this.ClearSlot(transaction);
                    this.ReturnLease(transaction.Lease);
                }
            }
        }

        /// <summary>
        /// The only place that gives a lease back to the gate, once per lease.
        /// </summary>
        private bool ReturnLease(TransactionLease lease)
        {
            if (!lease.TryReturn()) return false;
            _locker.ExitTransaction(lease.Admission);
            return true;
        }

        /// <summary>
        /// False when this thread's slot holds something else.
        /// </summary>
        private bool ClearSlot(TransactionService transaction)
        {
            try
            {
                if (!ReferenceEquals(_slot.Value, transaction)) return false;
                _slot.Value = null;
            }
            catch (ObjectDisposedException)
            {
                // The engine closed while this call was running; the slots went with it.
            }
            return true;
        }
    }
}
