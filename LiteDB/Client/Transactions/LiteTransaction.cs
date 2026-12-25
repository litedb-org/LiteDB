using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    /// <summary>One explicit transaction and all of its bound objects.</summary>
    internal sealed class LiteTransaction : ILiteTransaction
    {
        private readonly object _gate = new object();
        private TransactionContext _transaction;
        private SharedEngine.SharedHandleLease _shared, _sharedOperation;
        private readonly Client.Shared.SharedCallFailure _sharedFailure;
        private bool _sharedEntered;
        private volatile LiteTransactionState _outcome;
        private LiteDatabaseContext _client;
        private TransactionHandles _handles;
        private readonly HandleReaders _readers;
        private Thread _executing;
        private HandleCallLifetime _storageCall;
        private TransactionMonitor _storageMonitor;
        private bool _closing, _disposed;
        private readonly HandleCallScope _calls = new HandleCallScope();
        internal LiteTransaction(LiteEngine engine, BsonMapper mapper, TransactionHandles handles)
        {
            _readers = new HandleReaders(_gate);
            _handles = handles;
            _transaction = engine.BeginHandleTransaction();
            _client = new LiteDatabaseContext(new TransactionEngine(this), mapper);
        }

        internal LiteTransaction(SharedEngine.SharedHandleLease shared, BsonMapper mapper, TransactionHandles handles)
        {
            _readers = new HandleReaders(_gate);
            _handles = handles;
            _shared = shared;
            _sharedFailure = shared.CallFailure;
            _transaction = _shared.Context;
            _client = new LiteDatabaseContext(new TransactionEngine(this), mapper);
        }

        internal HandleCallScope Calls => _calls;
        public LiteTransactionState State => _transaction?.Outcome ?? _outcome;
        internal LiteEngine Storage => _transaction?.Engine ?? throw new InvalidOperationException("The transaction has completed.");

        /// <summary>Whether a call of this handle executes on the current thread.</summary>
        internal bool IsExecutingOnCurrentThread { get { using (UninterruptedLock.Enter(_gate)) return ReferenceEquals(_executing, Thread.CurrentThread); } }

        /// <summary>Whether a call of this handle executes on any thread.</summary>
        internal bool IsExecuting { get { using (UninterruptedLock.Enter(_gate)) return _executing != null; } }

        /// <summary>Wait up to <paramref name="milliseconds"/> for an executing call to return.</summary>
        internal void WaitForCallExit(int milliseconds)
        {
            using (UninterruptedLock.Enter(_gate)) if (_executing != null) UninterruptedLock.WaitOn(_gate, TimeSpan.FromMilliseconds(milliseconds));
        }

        /// <summary>Database close: refuse calls not yet admitted; an idle handle then stays idle.</summary>
        internal void RefuseNewCalls()
        {
            using (UninterruptedLock.Enter(_gate)) _closing = true;
        }

        /// <summary>False for a step of the handle's own query inside its executing call: it runs as a part of it.</summary>
        private bool Enter(bool step = false)
        {
            if (_shared != null) Client.Shared.TransactionHolderContext.Validate();
            // Before any side effect: the handle stays usable from a non-impersonating thread.
            using (UninterruptedLock.Enter(_gate))
            {
                if (step && ReferenceEquals(_executing, Thread.CurrentThread) && _calls.InClientCode) return false;
                _handles?.ThrowIfClosed();
                // A sequential call that lands during close sees the close, not an overlap;
                // reentry from the executing call's own callbacks is still reported as such.
                if ((_closing || _disposed) && !ReferenceEquals(_executing, Thread.CurrentThread))
                    throw new ObjectDisposedException(nameof(ILiteTransaction));
                if (_executing != null) throw new InvalidOperationException("Overlapping or reentrant transaction handle use is not supported. " +
                    "Inside a call of the handle only its own query results may be read; run other calls first, and use ToList() to keep their results.");
                if (State != LiteTransactionState.Active)
                    throw new InvalidOperationException("The transaction has completed and its bound objects cannot be reused.");
                _executing = Thread.CurrentThread;
            }
            try
            {
                EnterStorageCall();
                EnterShared();
                return true;
            }
            catch (Exception error)
            {
                try
                {
                    // Once its storage call is admitted, nobody else rolls this transaction back.
                    if (_storageCall != null) Abort(error);
                    else if (_transaction != null) { _transaction.Outcome = LiteTransactionState.Failed; ReleaseResources(error); }
                }
                finally { Exit(error); }
                throw;
            }
        }

        private void EnterStorageCall()
        {
            if (_transaction == null) return;
            var monitor = _transaction.Engine.HandleMonitor;
            monitor.EnterHandleCall(_transaction.Lease.Calls);
            _storageCall = _transaction.Lease.Calls;
            _storageMonitor = monitor;
        }

        private bool EnterCleanupStorage()
        {
            try { EnterStorageCall(); return true; }
            catch (Exception error) when (_transaction?.Engine.HandleUnavailableFailure() != null ||
                _transaction?.Transaction?.State == TransactionState.Disposed)
            {
                Abort(error);
                using (UninterruptedLock.Enter(_gate)) _disposed = true;
                return false;
            }
        }

        private void EnterShared()
        {
            if (_shared == null) return;
            _shared.Enter();
            _sharedOperation = _shared;
            _sharedEntered = true;
        }

        /// <summary>An error of leaving is attached to what the call throws (#2803). A completed one ends the way of an earlier error.</summary>
        private void Exit(Exception failure = null, bool completed = false)
        {
            if (failure != null) _sharedFailure?.Failed(failure); else if (completed) _sharedFailure?.Succeeded();
            try { if (_sharedEntered) { _sharedEntered = false; var operation = _sharedOperation; _sharedOperation = null; operation.Exit(); } }
            catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
            finally
            {
                var call = _storageCall;
                _storageCall = null;
                if (call != null) _storageMonitor.ExitHandleCall(call);
                _storageMonitor = null;
                ExitGuard();
            }
        }

        private void ExitGuard()
        {
            using (UninterruptedLock.Enter(_gate))
            {
                _executing = null;
                // Database close waits for an executing call before rolling back.
                Monitor.PulseAll(_gate);
            }
        }

        internal T Run<T>(Func<T> action, Action validate = null) => Run(action, HandleCallScope.Invoke, validate);
        internal T Run<TState, T>(TState state, Func<TState, T> action, Action validate = null, bool step = false)
        {
            if (!Enter(step))
            {
                validate?.Invoke();
                return _calls.Nested(state, action);
            }
            // Child lifetime misuse is an admission refusal, not a statement failure.
            try { validate?.Invoke(); }
            catch (Exception error) { Exit(error); throw; }
            return RunCore(state, action, true);
        }

        /// <summary>
        /// Detach a bound reader or enumerator and release it, or have the handle's close or
        /// completion release it. Disposal from a callback of the engine is refused.
        /// </summary>
        internal void DisposeBoundObject(Action detach, Action release)
        {
            bool nested;
            using (UninterruptedLock.Enter(_gate))
            {
                if (_closing || _disposed || State != LiteTransactionState.Active) { detach(); return; }
                nested = ReferenceEquals(_executing, Thread.CurrentThread);
                if (nested && !_calls.InClientCode)
                    throw new InvalidOperationException("Overlapping transaction disposal is not supported.");
                detach();
                // A foreach ending while another thread's call of this handle executes must not
                // leave its reader registered (which refuses commit): release it after that call.
                if (!nested && _executing != null) { _readers.Defer(release); return; }
                _executing = Thread.CurrentThread;
            }
            if (nested) { release(); return; }
            try { EnterStorageCall(); EnterShared(); } catch (Exception error) { Exit(error); throw; }
            RunCore(release, HandleCallScope.Invoke);
        }

        private T RunCore<TState, T>(TState state, Func<TState, T> action, bool statement = false)
        {
            Exception failure = null;
            try
            {
                using var budget = _calls.Budget(_transaction.Engine);
                using var binding = _calls.Bind(_transaction);
                try
                {
                    _transaction.Engine.ThrowIfHandleUnavailable();
                    if (!TransactionIntact) throw new InvalidOperationException("The handle transaction has been lost.");
                    _calls.Begin();
                    T result;
                    try { result = action(state); _calls.ThrowIfNestedFailed(); }
                    finally { _calls.InClientCode = false; }
                    _readers.DisposeDeferred();
                    return result;
                }
                catch (Exception error)
                {
                    // Refusals before mutation leave the transaction usable. Any other statement
                    // failure, or one whose engine transaction was rolled back, ends the handle.
                    if (!TransactionIntact || _calls.NestedFailed || (!(error is TransactionCapabilityException) && !(error is TransactionWaitRefusedException) &&
                        !(_transaction.Engine.IsHandleReadOnly && error is System.IO.IOException))) Abort(error);
                    failure = error;
                    throw;
                }
            }
            finally { Exit(failure, statement); }
        }

        // The handle's engine transaction is still current and active: nothing completed it.
        private bool TransactionIntact => _transaction.Transaction?.State == TransactionState.Active &&
            !_transaction.Aborted;

        // Only composed client operations may dispatch internally. Public wrappers always use Run.
        internal T Dispatch<T>(Func<T> action, bool authorizeEngine = true) => Dispatch(action, HandleCallScope.Invoke, authorizeEngine);
        internal T Dispatch<TState, T>(TState state, Func<TState, T> action, bool authorizeEngine = true)
        {
            using (UninterruptedLock.Enter(_gate))
                if (!ReferenceEquals(_executing, Thread.CurrentThread))
                    throw new InvalidOperationException("A bound engine call requires its transaction operation.");
            // Inside this handle's own call the thread is already bound to the context: no second frame.
            using var binding = TransactionContext.IsBound(_transaction) ? null : TransactionContext.Enter(_transaction);
            var client = _calls.InClientCode;
            _calls.InClientCode = false;
            try
            {
                if (!authorizeEngine) return action(state);
                using var dispatch = TransactionContext.Dispatch(_transaction.Engine);
                return action(state);
            }
            finally { _calls.InClientCode = client; }
        }

        private void ReleaseResources(Exception cause = null)
        {
            var failure = cause;
            try { _transaction.Engine.ReleaseDetachedHandleTransaction(_transaction); }
            catch (Exception cleanup)
            {
                if (failure == null) failure = cleanup;
                else failure.Attach("LiteDB.TransactionReleaseError", cleanup);
            }
            var handles = _handles;
            var shared = _shared;
            _shared = null;
            try { shared?.Dispose(); }
            catch (Exception cleanup)
            {
                if (failure == null) failure = cleanup;
                else failure.Attach("LiteDB.SharedHandleCleanup", cleanup);
            }
            finally
            {
                _outcome = _transaction.Outcome;
                _transaction = null;
                _calls.Release();
                _handles = null;
                _client = null;
                _readers.ForgetDeferred();
                handles.Completed(this);
            }
            if (cause == null && failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }

        private void Abort(Exception cause)
        {
            if (_transaction == null) return;
            _transaction.Outcome = LiteTransactionState.Failed;
            try
            {
                CloseReadersAndRollback(onlyIfActive: true);
            }
            catch (Exception cleanup) { cause.Attach("LiteDB.TransactionCleanupError", cleanup); }
            finally { _transaction.Outcome = LiteTransactionState.Failed; ReleaseResources(cause); }
        }

        internal IBsonDataReader Query(string collection, Query query) => Dispatch(() =>
        {
            if ((collection.StartsWith("$") && collection != "$indexes" && collection != "$cols") ||
                query.Into?.StartsWith("$") == true)
                throw new TransactionCapabilityException("External/system collection I/O is not supported inside transaction handles.");
            _calls.BeforeQuery(query);
            return (IBsonDataReader)_readers.Add(new TransactionReader(this, _transaction.Engine.Query(collection, query)));
        });

        internal void ReleaseReader(TransactionReader reader) =>
            Dispatch((_readers, reader), state => state._readers.Release(state.reader), authorizeEngine: false);

        private void CloseReadersAndRollback(bool onlyIfActive = false)
        {
            Exception failure = null;
            try { _readers.Close(); }
            catch (Exception error) { failure = error; }
            try
            {
                if (!onlyIfActive) Dispatch(() => _transaction.Engine.Rollback());
                else if (_transaction.Transaction?.State == TransactionState.Active)
                    Dispatch(() => _transaction.Engine.Rollback());
            }
            catch (Exception error)
            {
                if (failure == null) throw;
                failure.Attach("LiteDB.TransactionRollback", error);
            }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }

        public void Commit()
        {
            Utils.Reachability.Sometimes("api:ILiteTransaction.Commit");
            Enter();
            Exception failure = null;
            try
            {
                using var binding = TransactionContext.Enter(_transaction);
                try { _readers.DisposeDeferred(); }
                catch (Exception error) { failure = error; Abort(error); throw; }
                if (_readers.Count != 0) throw failure = new InvalidOperationException("Close transaction-bound readers before committing.");
                try
                {
                    // An engine that has already stopped commits nothing.
                    if (_transaction.Engine.HandleUnavailableFailure() != null)
                    {
                        _transaction.Outcome = LiteTransactionState.Failed;
                        _transaction.Engine.ThrowIfHandleUnavailable();
                    }
                    if (!TransactionIntact)
                    {
                        _transaction.Outcome = LiteTransactionState.Failed;
                        throw new InvalidOperationException("The handle transaction ended before commit; nothing was committed.");
                    }
                    if (!Dispatch(() => _transaction.Engine.Commit()))
                    {
                        // The engine no longer holds this transaction (a peer stopped or closed the
                        // engine first): this call committed nothing. Never report that as success.
                        _transaction.Outcome = LiteTransactionState.Failed;
                        _transaction.Engine.ThrowIfHandleUnavailable();
                        throw new InvalidOperationException("The transaction ended before it could commit; nothing was committed.");
                    }
                }
                catch (Exception error)
                {
                    // A peer engine close surfaces as raw failures of its services, locks or
                    // streams: once the engine stopped, report its published failure instead,
                    // unless this commit's own failure is what stopped it.
                    var published = error is LiteException ? null : _transaction.Engine.HandleUnavailableFailure();
                    failure = published == null || ReferenceEquals(published, error) || ReferenceEquals(published.InnerException, error)
                        ? error : published;
                    // A failed commit may already have published: never relabel it a rollback. A
                    // failure inside commit stops the engine; a refusal that left both the engine
                    // and the transaction untouched published nothing, so it rolls back.
                    if (_transaction.Outcome == LiteTransactionState.Active && failure == error &&
                        _transaction.Engine.HandleUnavailableFailure() == null && TransactionIntact)
                    {
                        _transaction.Outcome = LiteTransactionState.Failed;
                        try { CloseReadersAndRollback(onlyIfActive: true); }
                        catch (Exception cleanup) { error.Attach("LiteDB.TransactionCleanupError", cleanup); }
                        finally { _transaction.Outcome = LiteTransactionState.Failed; }
                    }
                    else if (_transaction.Outcome == LiteTransactionState.Active)
                        _transaction.Outcome = LiteTransactionState.Indeterminate;
                    if (failure != error) ExceptionDispatchInfo.Capture(failure).Throw();
                    throw;
                }
                finally { if (_transaction.Outcome != LiteTransactionState.Active) ReleaseResources(failure); }
            }
            catch (Exception error) { failure = failure ?? error; throw; }
            finally { Exit(failure, true); }
        }

        public void Rollback()
        {
            Utils.Reachability.Sometimes("api:ILiteTransaction.Rollback");
            // Already rolled back, by a failed statement or by an earlier call: a catch block keeps its own error.
            using (UninterruptedLock.Enter(_gate))
                if (_executing == null && (State == LiteTransactionState.Failed || State == LiteTransactionState.RolledBack)) return;
            Enter();
            try { RollbackCore(); }
            catch (Exception error) { Exit(error); throw; }
            Exit();
        }

        private void RollbackCore(bool onlyIfActive = false)
        {
            using var binding = TransactionContext.Enter(_transaction);
            Exception failure = null;
            try
            {
                CloseReadersAndRollback(onlyIfActive);
                _transaction.Outcome = LiteTransactionState.RolledBack;
            }
            catch (Exception error)
            {
                failure = error;
                if (_transaction.Outcome == LiteTransactionState.Active) _transaction.Outcome = LiteTransactionState.Failed;
                throw;
            }
            finally { ReleaseResources(failure); }
        }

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
            try { if (EnterCleanupStorage()) { EnterShared(); DisposeCore(); } }
            catch (Exception error) { try { Abort(error); } finally { Exit(error); } throw; }
            Exit();
        }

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

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public ILiteCollection<T> GetCollection<T>(string name = null, BsonAutoId autoId = BsonAutoId.ObjectId) =>
            Run(() =>
            {
                Utils.Reachability.Sometimes("api:ILiteTransaction.GetCollection");
                Utils.Reachability.Sometimes("api:ILiteTransaction.ILiteCollection");
                return (ILiteCollection<T>)new TransactionCollection<T>(this, new LiteCollection<T>(name, autoId, _client));
            });
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = LiteDatabase.DocumentCollectionJustification)]
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = LiteDatabase.DocumentCollectionJustification)]
        public ILiteCollection<BsonDocument> GetCollection(string name, BsonAutoId autoId = BsonAutoId.ObjectId) =>
            GetCollection<BsonDocument>(name ?? throw new ArgumentNullException(nameof(name)), autoId);
        public IEnumerable<string> GetCollectionNames() => Run(() =>
        {
            Utils.Reachability.Sometimes("api:ILiteTransaction.GetCollectionNames");
            return Dispatch(() => _transaction.Engine.GetTransactionCollectionNames());
        });
        public bool CollectionExists(string name)
        {
            Utils.Reachability.Sometimes("api:ILiteTransaction.CollectionExists");
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));
            return GetCollectionNames().Contains(name, StringComparer.OrdinalIgnoreCase);
        }
    }
}
