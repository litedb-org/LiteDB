using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// This class monitor all open transactions to manage memory usage for each transaction
    /// [Singleton - ThreadSafe]
    /// </summary>
    internal partial class TransactionMonitor : IDisposable
    {
        private readonly TransactionRegistry _transactions = new TransactionRegistry();
        private readonly ThreadLocal<TransactionService> _slot = new ThreadLocal<TransactionService>();
        private ThreadLocal<bool> _explicitAborted = new ThreadLocal<bool>();

        private readonly HeaderPage _header;
        private readonly LockService _locker;
        private readonly DiskService _disk;
        private readonly WalIndexService _walIndex;

        private readonly int _transactionPageLimit;
        private int _disposed;
        private bool _facade;
        private object _owner = new TransactionOwnerToken();
        internal object Owner => _owner;
        internal void ValidateOwner() => this.ThrowIfDisposed();
        internal TransactionMonitor CreateOwner()
        {
            var view = (TransactionMonitor)this.MemberwiseClone();
            view._owner = new TransactionOwnerToken();
            view._facade = true;
            view._handleOperations = new HandleOperationRegistry();
            view._explicitAborted = new ThreadLocal<bool>();
            return view;
        }

        private HandleOperationRegistry _handleOperations = new HandleOperationRegistry();
        internal void EnterHandleCall(HandleCallLifetime call) => _handleOperations.Enter(call);
        internal bool HandlesRefused => _handleOperations.Refused;
        internal void ExitHandleCall(HandleCallLifetime call) => _handleOperations.Exit(call);

        /// <summary>
        /// Admit nothing more: a Dispose began on the monitor this one replaces, and waits for the rebuild.
        /// </summary>
        internal void Refuse()
        {
            _handleOperations.Refuse();
            Interlocked.Exchange(ref _ordinaryEnded, 1);
        }

        internal void DrainHandleCalls()
        {
            _handleOperations.Refuse();
            // One of them may hold what an executing handle call waits for.
            if (_handleOperations.Running) this.EndOrdinaryTransactions();
            var handles = _transactions.Snapshot().Where(t => ReferenceEquals(t.FacadeOwner, _owner) &&
                t.Lease.Kind == TransactionOwnerKind.Handle).ToArray();
            foreach (var transaction in handles) transaction.Lease.Calls.Refuse();
            // An executing writer can wait for an idle owner's collection. Refusal
            // makes idle stay idle; release those owners before draining calls.
            foreach (var transaction in handles.Where(t => !t.Lease.Calls.Running))
            {
                if (transaction.CutOff()) this.EndTransaction(transaction);
            }
            _handleOperations.Drain();
        }

        internal void CloseOwner()
        {
            Interlocked.Exchange(ref _disposed, 1);
            this.DisposeExplicitAborted();
        }

        // The runtime guards all its thread-local slots with one lock, and an owner whose cleanup fails
        // stops the engine of every facade.
        private void DisposeExplicitAborted() => UninterruptedLock.Finish(_explicitAborted.Dispose);

        internal void DisposeOwner()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            this.EndOwned(transaction =>
            {
#if TESTING
                BeforeOwnerTransactionCleanup?.Invoke(transaction);
#endif
                return true;
            });
            this.DisposeExplicitAborted();
        }

#if TESTING
        internal Action BeforeTransactionRegistration;
        internal Action<TransactionService> BeforeOwnerTransactionCleanup { get; set; }
#endif
#if DEBUG || TESTING
        internal Action AfterTransactionExit { get; set; }
#endif

        // expose open transactions
        public ICollection<TransactionService> Transactions => _transactions.Snapshot();
        public int TransactionPageLimit => _transactionPageLimit;
        public TransactionService[] GetTransactionsSnapshot() => _transactions.Snapshot().ToArray();

        internal bool HasActiveTransaction(object owner)
        {
            return _transactions.Snapshot().Any(transaction =>
                ReferenceEquals(transaction.FacadeOwner, owner) &&
                transaction.State == TransactionState.Active);
        }

        public TransactionMonitor(HeaderPage header, LockService locker, DiskService disk, WalIndexService walIndex, int transactionPageLimit, object owner = null)
        {
            if (transactionPageLimit <= 0) throw new ArgumentOutOfRangeException(nameof(transactionPageLimit));

            _header = header;
            _locker = locker;
            _disk = disk;
            _walIndex = walIndex;
            _transactionPageLimit = transactionPageLimit;
            if (owner != null) _owner = owner;
        }

        // Header writes and host maintenance must check the foreign facade rule
        // before applying their own transaction or multiple-facade restrictions.
        internal void EnsureWriteAllowed()
        {
            this.ThrowIfDisposed();
            var transaction = _slot.Value;
            if (transaction != null && transaction.State != TransactionState.Disposed && !transaction.IsAbandoned &&
                (!ReferenceEquals(transaction.FacadeOwner, _owner) || TransactionContext.For(this) != null))
                throw LiteException.SameThreadTransaction();
        }

        /// <summary>
        /// The transaction of this thread or handle, or a new one. A caller that another thread's
        /// Dispose must not disturb uses <see cref="EnterTransaction"/>.
        /// </summary>
        public TransactionService GetTransaction(bool create, bool queryOnly, out bool isNew)
        {
            var transaction = this.FindOrCreate(create, queryOnly, out isNew);
            if (isNew) this.ExitCall(transaction);
            return transaction;
        }

        private TransactionService FindOrCreate(bool create, bool queryOnly, out bool isNew)
        {
            this.ThrowIfDisposed();
            var context = TransactionContext.For(this);
            if (context != null)
            {
                isNew = false;
                var bound = context.Transaction;
                if (bound == null || bound.State != TransactionState.Active)
                    throw new InvalidOperationException("The handle transaction is no longer active.");
                return bound;
            }
            var transaction = _slot.Value;
            // A transaction of this facade that was ended answers for itself (see EnterTransaction). Its
            // thread may have forgotten it for another facade's: "no transaction" would be wrong then.
            if (!ReferenceEquals(transaction?.FacadeOwner, _owner)) this.ThrowIfOrdinaryEnded();

            if (create && transaction == null)
            {
                isNew = true;

#if TESTING
                if (BeforeTransactionRegistration != null)
                {
                    Reachability.FaultPoint("BeforeTransactionRegistration");
                    BeforeTransactionRegistration();
                }
#endif
                this.ThrowIfDisposed();

                var lease = TransactionLease.Legacy(_owner);
                try
                {
                    // Checkpoint can reset the WAL ID sequence only while holding
                    // exclusive admission. Take our lease before reserving an ID.
                    if (_locker.EnterTransaction(lease.Admission)) lease.Take();
                    this.ThrowIfDisposed();
                    transaction = new TransactionService(_header, _locker, _disk, _walIndex, _transactionPageLimit, this, queryOnly, lease);
                    transaction.StartInCall();
                    _transactions.Add(transaction);

                    this.ThrowIfDisposed();
                    this.ThrowIfOrdinaryEnded();
                    if (queryOnly == false) _slot.Value = transaction;
                }
                catch
                {
                    try
                    {
                        if (transaction != null) this.RemoveTransaction(transaction);
                    }
                    finally
                    {
                        this.ReturnLease(lease);
                    }
                    throw;
                }
            }
            else
            {
                isNew = false;
                if (transaction != null && !ReferenceEquals(transaction.FacadeOwner, _owner))
                {
                    // Its facade was disposed on another thread, which may still be rolling it back.
                    if (transaction.State == TransactionState.Disposed || transaction.IsAbandoned)
                    {
                        _slot.Value = null;
                        return this.FindOrCreate(create, queryOnly, out isNew);
                    }
                    if (create && !queryOnly)
                    {
                        // Legacy transactions are thread-bound. Phase 4 will add
                        // thread-independent handles; until then, refuse a foreign
                        // same-thread write immediately so it cannot wait on work
                        // that only the owning facade/thread can complete.
                        throw LiteException.SameThreadTransaction();
                    }
                    // A query needs a transaction too, and the thread's slot holds the
                    // other facade's. Refuse it by name, as before writes were narrowed;
                    // never hand the caller a null transaction.
                    if (create)
                        throw new InvalidOperationException(
                            "Another Direct facade owns this thread's explicit transaction. Complete it before querying through this facade on the same thread.");
                    return null;
                }
            }

            return transaction;
        }

        internal TransactionService CreateTransaction(TransactionLease lease)
        {
            if (lease == null || lease.Kind != TransactionOwnerKind.Handle ||
                !ReferenceEquals(lease.Facade, _owner))
                throw new ArgumentException("Handle lease must belong to this facade.", nameof(lease));
            EnsureWriteAllowed();
            if (_slot.Value != null && _slot.Value.State != TransactionState.Disposed && !_slot.Value.IsAbandoned)
                throw LiteException.SameThreadTransaction();
            lease.Claim();
            TransactionService transaction = null;
            try
            {
                if (_locker.EnterTransaction(lease.Admission)) lease.Take();
                ThrowIfDisposed();
                transaction = new TransactionService(_header, _locker, _disk, _walIndex,
                    _transactionPageLimit, this, false, lease);
                transaction.StartInCall();
                _transactions.Add(transaction);
                ThrowIfDisposed();
                // A Dispose that waits for a rebuild has refused the handles' calls and ended those it found. This one
                // could never complete, and the rebuild would wait for it.
                if (this.HandlesRefused) throw LiteException.EngineDisposed();
            }
            catch
            {
                try { if (transaction != null) this.RemoveTransaction(transaction); }
                finally { this.ReturnLease(lease); }
                throw;
            }
            this.ExitCall(transaction);
            return transaction;
        }

        /// <summary>
        /// Dispose and remove transaction from monitor
        /// without releasing thread lock
        /// </summary>
        private void RemoveTransaction(TransactionService transaction)
        {
            try
            {
                transaction.Dispose();
            }
            finally
            {
                _transactions.Remove(transaction);
            }
        }

        /// <summary>
        /// Release current thread transaction
        /// </summary>
        public void ReleaseTransaction(TransactionService transaction)
        {
            try
            {
                this.RemoveTransaction(transaction);
            }
            finally
            {
                try
                {
                    // Rebuild may dispose the monitor and disk as soon as the transaction
                    // lease is released. Finish service cleanup before admitting it.
                    if (!transaction.QueryOnly && transaction.Lease.Kind == TransactionOwnerKind.Legacy)
                    {
                        ENSURE(this.ClearSlot(transaction), "current thread must contains transaction parameter");
                    }
                    _disk.Cache.TrimToLimit();
                }
                finally
                {
                    var returned = this.ReturnLease(transaction.Lease);
#if DEBUG || TESTING
                    if (returned) AfterTransactionExit?.Invoke();
#endif
                }
            }
        }

        /// <summary>
        /// Remember that a failed operation rolled back this thread's explicit transaction, so that
        /// the caller's pending Commit is not mistaken for a completion from a foreign thread.
        /// </summary>
        public void MarkExplicitAbort()
        {
            var context = TransactionContext.For(this);
            if (context != null) { context.Aborted = true; return; }
            // Dispose on another thread may already have released the slot; a closing engine has nothing left to complete.
            try
            {
                UninterruptedLock.Finish(() => _explicitAborted.Value = true);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Read and clear the mark left by <see cref="MarkExplicitAbort"/> on the current thread.
        /// </summary>
        public bool ConsumeExplicitAbort()
        {
            var context = TransactionContext.For(this);
            if (context != null) { var aborted = context.Aborted; context.Aborted = false; return aborted; }
            try
            {
                var aborted = _explicitAborted.Value;
                if (aborted) _explicitAborted.Value = false;
                return aborted;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        /// <summary>
        /// Check whether a transaction reached its fixed page-retention limit.
        /// </summary>
        public bool CheckSafepoint(TransactionService trans)
        {
            return trans.Pages.TransactionSize >= trans.MaxTransactionSize;
        }

        /// <summary>
        /// The engine closes: dispose all open transactions and return their leases. One that a call is
        /// still using ends with that call; only its files are closed now.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var cleanup = new LiteDB.Utils.TryCatch();
            // Cut off all of them before ending one: a write that waits for the collection of an idle
            // transaction goes on as soon as that one ends, and must not commit any more.
            var idle = new List<TransactionService>();
            foreach (var transaction in _transactions.Close())
            {
                Reachability.Sometimes("maintenance:close-during-active-transaction");
#if DEBUG || TESTING
                if (!ReferenceEquals(transaction.OwnerThread, Thread.CurrentThread)) Reachability.Sometimes("maintenance:close-during-foreign-transaction");
#endif
                if (transaction.CutOff()) idle.Add(transaction);
                else cleanup.Catch(transaction.AbandonReader);
            }
            foreach (var transaction in idle) cleanup.Catch(() => this.EndTransaction(transaction));

            cleanup.Catch(_slot.Dispose);
            cleanup.Catch(this.DisposeExplicitAborted);
            if (cleanup.Exceptions.Count > 0) throw new AggregateException(cleanup.Exceptions);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) == 0) return;
            // The host's state stays valid while another facade is open, so a call after this facade's
            // Dispose gets here: answer as a sole engine's state does.
            if (_facade) throw LiteException.EngineDisposed();
            throw new ObjectDisposedException(nameof(TransactionMonitor));
        }
    }
}
