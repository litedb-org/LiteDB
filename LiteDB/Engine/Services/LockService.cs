using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Lock service are collection-based locks. Lock will support any threads reading at same time. Writing operations will be locked
    /// based on collection. Eventualy, write operation can change header page that has an exclusive locker for.
    /// [ThreadSafe]
    /// </summary>
    internal class LockService : IDisposable
    {
        private readonly Func<TimeSpan> _getTimeout;
        private readonly object _budgetKey;

        private readonly TransactionGate _transaction = new TransactionGate();
        private readonly ConcurrentDictionary<string, CollectionLock> _collections = new ConcurrentDictionary<string, CollectionLock>(StringComparer.OrdinalIgnoreCase);

#if DEBUG || TESTING
        internal Action BeforeTransactionAdmission { get; set; }
        internal Action BeforeExclusiveAdmission { get; set; }
        internal Action AfterExclusiveAdmission { get; set; }
#endif

        internal LockService(EnginePragmas pragmas)
            : this(() => pragmas.Timeout)
        {
        }

        /// <param name="getTimeout">The TIMEOUT of the database.</param>
        /// <param name="budgetKey">Names the database for <see cref="TransactionWaitBudget"/> when another
        /// layer opens budgets for it too; otherwise its facades share this service, which then names it.</param>
        internal LockService(Func<TimeSpan> getTimeout, object budgetKey = null)
        {
            _getTimeout = getTimeout;
            _budgetKey = budgetKey ?? this;
        }

        /// <summary>The database whose waits share one budget: see <see cref="TransactionWaitBudget"/>.</summary>
        internal object BudgetKey => _budgetKey;

        /// <summary>
        /// Return if current thread have open transaction
        /// </summary>
        public bool IsInTransaction => _transaction.IsReadLockHeld || _transaction.IsWriteLockHeld;

        /// <summary>
        /// Return how many transactions are opened
        /// </summary>
        public int TransactionsCount => _transaction.CurrentReadCount;

        /// <summary>
        /// Enter transaction read lock - should be called just before enter a new transaction
        /// </summary>
        public void EnterTransaction() => EnterTransaction(Thread.CurrentThread);

        /// <summary>
        /// False when the current thread is inside its own exclusive operation: no lease was taken,
        /// and none may be returned.
        /// </summary>
        internal bool EnterTransaction(object owner)
        {
#if DEBUG || TESTING
            BeforeTransactionAdmission?.Invoke();
#endif
            // if current thread already in exclusive mode, just exit
            if (_transaction.IsWriteLockHeld) return false;

            using var own = TransactionWaitBudget.Of(_budgetKey);
            try
            {
                var timeout = TransactionWaitBudget.Timeout(_getTimeout());
                if (_transaction.TryEnterReadLock(timeout, owner) == false)
                    throw LiteException.LockTimeout("transaction", timeout);
                return true;
            }
            catch (ObjectDisposedException) when (!TransactionBeginScope.Token.IsCancellationRequested)
            {
                // Rebuild can dispose the old admission gate while a new operation
                // is queued behind its exclusive lease. Expose the engine contract,
                // not the implementation detail of the retired gate.
                Reachability.Sometimes("maintenance:operation-refused-by-close");
                throw LiteException.EngineDisposed();
            }
        }

        /// <summary>
        /// Exit transaction read lock
        /// </summary>
        public void ExitTransaction(object owner)
        {
            _transaction.ExitReadLock(owner);
        }

        /// <summary>
        /// Enter collection write lock mode (only 1 collection per time can have this lock)
        /// </summary>
        public void EnterLock(string collectionName) => EnterLock(collectionName, Thread.CurrentThread);

        internal void EnterLock(string collectionName, object owner)
        {
            ENSURE(_transaction.HasReadLease(owner) || _transaction.IsWriteLockHeld, "Use EnterTransaction() before EnterLock(name)");

            // get collection lock from dictionary (or create new if it does not exist)
            var collection = _collections.GetOrAdd(collectionName, (s) => new CollectionLock());

            using var own = TransactionWaitBudget.Of(_budgetKey);
            var timeout = TransactionWaitBudget.Timeout(_getTimeout());
            if (collection.TryEnter(owner, timeout) == false) throw LiteException.LockTimeout("write", collectionName, timeout);
        }

        /// <summary>
        /// Exit collection in reserved lock
        /// </summary>
        public void ExitLock(string collectionName) => ExitLock(collectionName, Thread.CurrentThread);

        internal void ExitLock(string collectionName, object owner)
        {
            if (_collections.TryGetValue(collectionName, out var collection) == false) throw LiteException.CollectionLockerNotFound(collectionName);

            collection.Exit(owner);
        }

        /// <summary>
        /// Enter all database in exclusive lock. Wait for all transactions finish. In exclusive mode no one can enter in new transaction (for read/write)
        /// If current thread already in exclusive mode, returns false
        /// </summary>
        public bool EnterExclusive()
        {
#if DEBUG || TESTING
            BeforeExclusiveAdmission?.Invoke();
#endif
            // if current thread already in exclusive mode
            if (_transaction.IsWriteLockHeld) return false;

            // wait finish all transactions before enter in reserved mode
#if DEBUG || TESTING
            if (_transaction.CurrentReadCount > 0) Reachability.Sometimes("maintenance:rebuild-waits-for-active-transactions");
#endif
            using var own = TransactionWaitBudget.Of(_budgetKey);
            var timeout = TransactionWaitBudget.Timeout(_getTimeout());
            if (_transaction.TryEnterWriteLock(timeout, refusable: true) == false) throw LiteException.LockTimeout("exclusive", timeout);

#if DEBUG || TESTING
            AfterExclusiveAdmission?.Invoke();
#endif
            return true;
        }

        /// <summary>
        /// The database is closing: a thread that waits in <see cref="EnterExclusive"/>, or would, gets ENGINE_DISPOSED.
        /// </summary>
        internal void RefuseExclusiveWait(bool refuse) => _transaction.RefuseWriterWait(refuse);

        /// <summary>
        /// Try exclusive mode, optionally queueing briefly behind readers. Timeout returns false, and so
        /// does an interrupt, which the thread keeps: a commit that tries a checkpoint has succeeded.
        /// If mustExit returns true, must call ExitExclusive after use
        /// </summary>
        public bool TryEnterExclusive(out bool mustExit, bool waitForReaders = false, int milliseconds = 10)
        {
            // if already in exclusive mode return true but "enter" indicator must be false (do not exit)
            if (_transaction.IsWriteLockHeld)
            {
                mustExit = false;
                return true;
            }

            // if there is any open transaction, exit with false; also when one of this thread's callers is a
            // call of a transaction handle, which would have to return first
            if (_transaction.IsReadLockHeld || (!waitForReaders && _transaction.CurrentReadCount > 0) ||
                _transaction.IsHeldByExecutingHandle)
            {
                mustExit = false;
                return false;
            }

            using var own = TransactionWaitBudget.Of(_budgetKey);
            // try enter in exclusive mode - but if not possible, just exit with false
            mustExit = false;
            try
            {
                if (_transaction.TryEnterWriteLock(milliseconds) == false) return false;
            }
            catch (ThreadInterruptedException)
            {
                Thread.CurrentThread.Interrupt();
                return false;
            }

            ENSURE(_transaction.RecursiveReadCount == 0, "must have no other transaction here");

            // now, current thread are in exclusive mode (must run ExitExclusive to exit)
            mustExit = true;
            return true;
        }

        /// <summary>
        /// Exit exclusive lock
        /// </summary>
        public void ExitExclusive()
        {
            _transaction.ExitWriteLock();
        }

        public void Dispose()
        {
            try
            {
                _transaction.Dispose();
            }
            catch (SynchronizationLockException)
            {
            }
        }
    }
}
