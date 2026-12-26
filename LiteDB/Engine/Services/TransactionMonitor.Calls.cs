using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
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
        /// End a transaction that the calling thread just created and does not use: at once, or when the call
        /// that it still counts leaves it.
        /// </summary>
        internal void Discard(TransactionService transaction)
        {
            if (transaction.CutOff()) this.EndCutOff(transaction);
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
            // A full fence between this mark and the look at the registry. A creating thread registers first
            // (also with a full fence) and then reads the mark, so one of the two sees the other.
            Interlocked.Exchange(ref _ordinaryEnded, 1);
            this.EndOwned(transaction => transaction.Lease.Kind == TransactionOwnerKind.Legacy);
        }

        /// <summary>
        /// End this facade's transactions. One that a call is using right now, on any thread, is only cut
        /// off: that call fails at its next step and ends it. Waiting for it here could deadlock, since a
        /// Dispose can run in a callback that holds what the call waits for.
        /// </summary>
        private void EndOwned(Func<TransactionService, bool> filter)
        {
            // Cut off all of them before ending one: a write that waits for the collection of an idle
            // transaction goes on as soon as that one ends, and must not commit any more.
            var idle = new List<TransactionService>();
            foreach (var transaction in _transactions.Snapshot())
            {
                if (ReferenceEquals(transaction.FacadeOwner, _owner) && filter(transaction) && transaction.CutOff()) idle.Add(transaction);
            }
            // Nobody else ends those that are left when one fails.
            ExceptionDispatchInfo failure = null;
            foreach (var transaction in idle)
            {
                try { this.EndCutOff(transaction); }
                catch (Exception ex) { failure ??= ExceptionDispatchInfo.Capture(ex); }
            }
            failure?.Throw();
        }

        private int _ordinaryEnded;

        private void ThrowIfOrdinaryEnded()
        {
            if (Volatile.Read(ref _ordinaryEnded) != 0) throw LiteException.EngineDisposed();
        }

        private void EndCutOff(TransactionService transaction)
        {
            try
            {
                this.EndTransaction(transaction);
            }
            catch (Exception ex)
            {
                // An engine that closes only drops what the transaction still held. It refuses the rollback
                // from its first moment on, before its transactions are closed. The call says itself how it
                // ended: this refusal must not replace the answer of a commit whose outcome is unknown.
                var closing = _transactions.Closed || _disk.EngineClosing;
                _disk.StopAfterRollbackFailure(ex);
                if (!closing) throw;
                LOG($"ending a transaction of a closing engine failed: {ex.Message}", "ERROR");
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
