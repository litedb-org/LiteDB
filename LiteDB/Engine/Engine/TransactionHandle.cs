using System;
using System.Linq;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        // Never identify a facade by its shared core: sibling facades share services,
        // while each monitor view and each handle retain independent ownership.
        internal void ValidateHandleContext(TransactionContext context)
        {
            _state.Validate();
            _monitor.ValidateOwner();
            if (!ReferenceEquals(context.Engine, this) ||
                !ReferenceEquals(context.Host, (object)_host ?? _disk) ||
                !ReferenceEquals(context.Facade, _monitor.Owner) ||
                !ReferenceEquals(context.Lease.Facade, _monitor.Owner) ||
                (context.Transaction != null && !ReferenceEquals(context.Transaction.Lease, context.Lease)))
                throw new InvalidOperationException("Handle context does not belong to this host and facade.");
        }

        internal TransactionContext BeginHandleTransaction()
        {
            this.ValidatePublicDispatch();
            var state = System.Threading.Volatile.Read(ref _state);
            state.Validate();
#if TESTING
            AfterStateRead?.Invoke();
#endif
            var monitor = _monitor;
            var context = new TransactionContext(this, (object)_host ?? _disk, monitor.Owner);
            using var budget = new TransactionWaitBudget(HandleTimeout, WaitBudgetKey);
            try { context.Transaction = monitor.CreateTransaction(context.Lease); }
            catch (Exception ex) when (state.ClosedCallError(ex) != null) { throw state.ClosedCallError(ex) ?? ex; }
            if (state.Disposed)
            {
                // As in EnterTransaction: the monitor can be the one of a reopened engine.
                monitor.Discard(context.Transaction);
                throw state.Failure ?? LiteException.EngineDisposed();
            }
            context.Transaction.ExplicitTransaction = true;
            return context;
        }

        internal void ReleaseDetachedHandleTransaction(TransactionContext context)
        {
            if (context.Transaction?.State != TransactionState.Active &&
                _monitor.GetTransactionsSnapshot().Contains(context.Transaction))
                _monitor.ReleaseTransaction(context.Transaction);
        }

        internal TransactionMonitor HandleMonitor => _monitor;

        /// <summary>
        /// The database is closing: see <see cref="TransactionMonitor.EndOrdinaryTransactions"/>.
        /// </summary>
        internal void EndOrdinaryTransactions()
        {
            _host?.BeginDispose(_lifetime);
            _monitor.EndOrdinaryTransactions();
        }

        internal TimeSpan HandleTimeout => _header.Pragmas.Timeout;

        internal object WaitBudgetKey => _locker.BudgetKey;

        internal bool IsHandleReadOnly => _settings.ReadOnly || _settings.ReadOnlyStorage;
        internal Exception HandleUnavailableFailure()
        {
            try { _state.Validate(); _monitor.ValidateOwner(); return null; }
            catch (Exception error) { return error; }
        }
        /// <summary>Neither closed nor stopped by a failure.</summary>
        internal bool IsOpen => !_state.Disposed && !this.StorageUncertain;

        internal void ThrowIfHandleUnavailable() { _state.Validate(); _monitor.ValidateOwner(); }

        internal string[] GetTransactionCollectionNames() => AutoReadTransaction(transaction =>
            _header.GetCollections().Select(x => x.Key).Concat(transaction.Snapshots.Where(x => x.CollectionPage != null).Select(x => x.CollectionName)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());

        private void ValidatePublicDispatch()
        {
            if (!TransactionContext.ConsumeDispatch(this) && TransactionContext.For(this) != null)
                throw new InvalidOperationException("Raw engine reentry cannot inherit a handle transaction.");
        }

        private void RefuseHandleMaintenance()
        {
            if (TransactionContext.For(this) != null)
                throw new NotSupportedException("This operation is unavailable through a transaction handle.");
        }

        // Dispose drains this facade's executing handle calls. From inside one of them,
        // including a nested ordinary call (which masks the binding but keeps the frame),
        // that drain would wait for its own caller forever. Another engine of the same owner, such as the
        // read snapshot of a Shared connection whose reader ends here, has no such calls.
        private void RefuseDisposeInsideHandleCall()
        {
            if (_monitor != null && TransactionContext.IsExecuting(this))
                throw new InvalidOperationException("A Direct engine cannot be disposed from inside one of its own transaction handle operations.");
        }
    }
}
