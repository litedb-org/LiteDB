using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.IO;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Initialize a new transaction. Transaction are created "per-thread". There is only one single transaction per thread.
        /// Return true when created; false joins the current thread transaction. Keep the block synchronous, with no await.
        /// </summary>
        public bool BeginTrans()
        {
            this.ValidatePublicDispatch();
            this.RefuseHandleMaintenance();
            _state.Validate();

            // A read-only engine accepts explicit transactions, as 5.0.21 did, so that code which
            // reads in one works on it. Every write is still rejected, when it is made.
            var transacion = this.EnterTransaction(out var isNew);
            Exception failure = null;

            try
            {
                if (transacion.OpenCursorCount > 0) throw new LiteException(LiteException.TRANSACTION_IN_USE, "This thread contains an open cursors/query. Close cursors before Begin()");

                if (isNew) transacion.ExplicitTransaction = true;

                _monitor.ConsumeExplicitAbort();

                LOG(isNew, $"begin trans", "COMMAND");

                return isNew;
            }
            catch (Exception ex) when (ex.Note(out failure)) { throw; }
            finally
            {
                transacion.ExitCall(failure);
            }
        }

        /// <summary>
        /// Persist all dirty pages into LOG file
        /// </summary>
        public bool Commit()
        {
            this.ValidatePublicDispatch();
            _state.Validate();

            var transaction = this.GetTransactionForCompletion(commit: true);

            if (transaction == null) return false;

            Exception failure = null;

            try
            {
                if (transaction.RunningOperations > 0)
                    throw new LiteException(LiteException.TRANSACTION_IN_USE, "Cannot commit from code that a write operation of this transaction runs, such as its document source: the operation is not complete.");
                // do not accept explicit commit transaction when contains open cursors running
                if (transaction.OpenCursorCount > 0) throw new LiteException(LiteException.TRANSACTION_IN_USE, "Current transaction contains open cursors. Close cursors before run Commit()");

                if (transaction.State == TransactionState.Active)
                {
                    // A failed safepoint discarded pages this transaction changed: never publish the rest.
                    if (transaction.WriteFailure != null)
                    {
                        var error = TransactionService.WriteFailed(transaction.WriteFailure);
                        this.RollbackAfterFailure(transaction, error);
                        var context = TransactionContext.For(this);
                        if (context != null) context.Outcome = LiteTransactionState.Failed;
                        if (_state.ClosedUnderCall(error)) throw LiteException.CallCutOff(error);
                        throw error;
                    }

                    this.CommitAndReleaseTransaction(transaction);

                    return true;
                }
            }
            catch (Exception ex) when (ex.Note(out failure)) { throw; }
            finally
            {
                transaction.ExitCall(failure);
            }

            return false;
        }

        /// <summary>
        /// Do rollback to current transaction. Clear dirty pages in memory and return new pages to main empty linked-list
        /// </summary>
        public bool Rollback()
        {
            this.ValidatePublicDispatch();
            _state.Validate();

            var transaction = this.GetTransactionForCompletion(commit: false);

            if (transaction == null) return false;

            try
            {
                if (transaction.State != TransactionState.Active) return false;

                this.RollbackAndReleaseTransaction(transaction);

                return true;
            }
            finally
            {
                transaction.ExitCall();
            }
        }

        /// <summary>
        /// Create (or reuse) a transaction an add try/catch block. Commit transaction if is new transaction
        /// </summary>
        private T AutoTransaction<T>(Func<TransactionService, T> fn) => this.ExecuteAutoTransaction(fn, true);

        /// <summary>
        /// The end of a statement's input failed, and the statement throws an earlier error: a file that turned out damaged
        /// stops the engine all the same. The earlier error comes first: when it is one that stops the engine, later calls
        /// name it, and only its damage marks the file for recovery.
        /// </summary>
        private void StopOnDamage(Exception first, Exception cleanup)
        {
            _state.Handle(first, passesOn: true);
            _state.Handle(cleanup);
        }

        private T AutoReadTransaction<T>(Func<TransactionService, T> fn) => this.ExecuteAutoTransaction(fn, false);

        private T ExecuteAutoTransaction<T>(Func<TransactionService, T> fn, bool write)
        {
            _state.Validate();

            if (write && _settings.ReadOnly) throw new IOException("Cannot modify a read-only database.");

            // Without a caller log, changes would only reach the engine-owned volatile WAL:
            // non-writable storage cannot checkpoint it before the engine releases it.
            if (write && _settings.ReadOnlyStorage && _settings.LogStream == null)
                throw new IOException("Cannot modify read-only storage without a caller-supplied writable log stream.");

            var transaction = this.EnterTransaction(out var isNew, write);
            Exception failure = null;

            try
            {
                return this.ExecuteInTransaction(transaction, isNew, fn);
            }
            catch (Exception ex) when (ex.Note(out failure)) { throw; }
            finally
            {
                transaction.ExitCall(failure);
            }
        }

        private TransactionService EnterTransaction(out bool isNew, bool write = false)
        {
            var state = Volatile.Read(ref _state);
#if TESTING
            AfterStateRead?.Invoke();
#endif
            try
            {
                var monitor = _monitor;
                if (write) monitor.EnsureWriteAllowed();
                var transaction = monitor.EnterTransaction(true, false, out isNew);
                if (!state.Disposed) return transaction;

                // The engine closed since. A rebuild may have opened it again, and the monitor can be the new
                // engine's: nobody else would end a transaction that this call leaves there.
                if (isNew) monitor.Discard(transaction);
                monitor.ExitCall(transaction);
                throw state.Failure ?? LiteException.EngineDisposed();
            }
            catch (Exception ex) when (state.ClosedCallError(ex) != null)
            {
                throw state.ClosedCallError(ex) ?? ex;
            }
        }

        /// <summary>
        /// Header writes and maintenance: the engine is open, and this thread has no transaction of another facade.
        /// </summary>
        private void EnsureWriteAllowed()
        {
            var state = Volatile.Read(ref _state);
            state.Validate();
#if TESTING
            AfterStateRead?.Invoke();
#endif
            try { _monitor.EnsureWriteAllowed(); }
            catch (Exception ex) when (state.ClosedCallError(ex) != null) { throw state.ClosedCallError(ex) ?? ex; }
        }

        private T ExecuteInTransaction<T>(TransactionService transaction, bool isNew, Func<TransactionService, T> fn)
        {
            // A commit says itself what became of it.
            var committing = false;
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard

            // A rebuild inside the operation, possible after a rollback, replaces the state. This one knows its failures.
            var state = _state;

            try
            {
                T result;
                transaction.RunningOperations++;
                try { result = fn(transaction); }
                finally { transaction.RunningOperations--; }

                // Caller code that runs inside the operation (a document source) can use this engine too, and
                // swallow a failure that rolled this transaction back, or roll it back itself: nothing is left to commit.
                if (transaction.State != TransactionState.Active)
                {
                    _state.Validate();
                    throw new LiteException(0, "The operation was not stored: its transaction was rolled back by an operation of the document source.");
                }

                // A failed safepoint discarded pages this transaction changed: never publish the rest.
                if (transaction.WriteFailure != null) throw TransactionService.WriteFailed(transaction.WriteFailure);

                // if this transaction was auto-created for this operation, commit & dispose now
                if (isNew)
                {
                    committing = true;
                    this.CommitAndReleaseTransaction(transaction);
                }

                return result;
            }
            catch(Exception ex)
            {
                // Snapshot lock admission refused before this statement could mutate.
                // An escaping refusal from a nested callback belongs to another owner
                // and follows the normal outer-statement rollback path below. One handler,
                // not a filtered catch that rethrows before this one: Native AOT (.NET 8)
                // ran this handler as well after such a rethrow, failing the handle.
                if (ex is TransactionWaitRefusedException refused && !isNew &&
                    ReferenceEquals(refused.RequestOwner, transaction.Lease.LockOwner)) throw;

                // Now: a rollback that fails below stops the engine too, and only adds to this error.
                failure = NestingGuard.Capture(ex);
                if (!committing && _state.CutOffError(ex) is Exception cutOff) failure = ExceptionDispatchInfo.Capture(cutOff);

                var context = TransactionContext.For(this);
                if (context != null) context.Outcome = LiteTransactionState.Failed;
                // On a closed engine there is nothing to roll back to: the call that leaves the
                // transaction last releases what it holds.
                if (state.Handle(ex) && transaction.State == TransactionState.Active && !_state.Disposed)
                {
                    // Constraint errors can also reveal a pending predecessor.
                    // Establish that dependency before returning the original error.
                    // The wait can fail; the statement's transaction must
                    // still be rolled back and unregistered, or the next write on this thread
                    // would reuse it and be acknowledged without a commit. A dependency
                    // failure is thrown instead of the original error, which may rest on
                    // work that is lost, and carries it. A failure of the rollback never
                    // replaces either: it stops the engine and is attached (#2803).
                    Exception dependency = null;
                    try { _disk.CompleteCommitTicket(transaction.Pages.CommitTicket); }
                    catch (Exception error)
                    {
                        // Every call on a stopped engine throws the same object: attach to one of this call.
                        dependency = ReferenceEquals(error, _state.Failure) ? new IOException(error.Message, error) : error;
                        dependency.Attach(SecondaryFailure.StatementError, ex);
                    }
                    this.RollbackAfterFailure(transaction, dependency ?? ex);
                    if (transaction.Lease.Kind == TransactionOwnerKind.Handle) context.Outcome = LiteTransactionState.Failed;

                    if (transaction.ExplicitTransaction) _monitor.MarkExplicitAbort();
                    if (dependency != null) ExceptionDispatchInfo.Capture(dependency).Throw();
                }

                // Or closed meanwhile.
                if (!committing && _state.ClosedUnderCall(failure.SourceException)) failure = ExceptionDispatchInfo.Capture(LiteException.CallCutOff(ex));
            }

            failure.Throw();
            return default;
        }

        /// <summary>
        /// A failure of the storage a completion wrote to: it is recorded before the engine stops.
        /// </summary>
        private static bool IsStorageFailure(Exception ex) => ex is IOException;

        private void CommitAndReleaseTransaction(TransactionService transaction)
        {
            // Last look before anything is confirmed. From here the commit wins over a Dispose, which
            // leaves the transaction to this call: it completes, and its success is reported.
            // A failure that the documents of the caller hid, and that stopped the engine, is the reason.
            if (transaction.IsCutOff) _state.ThrowIfStopped();
            transaction.ThrowIfCutOff();
            var changed = transaction.HasChanges;
            var pages = transaction.Pages;
            if (changed) this.RequireAdmittedFile();

            var state = _state;
            var context = TransactionContext.For(this);
            if (context != null) context.Outcome = LiteTransactionState.Indeterminate;
            try
            {
                transaction.Commit();
                // Commit returns only after the current durable-prefix ticket is covered.
                // Record that fact before cleanup can throw or dispose the service.
                if (context != null) context.Outcome = LiteTransactionState.Committed;
                _monitor.ReleaseTransaction(transaction);
            }
            catch (Exception ex)
            {
                Reachability.Sometimes("maintenance:fatal-during-commit");
#if DEBUG || TESTING
                if (_state.Disposed) Reachability.Sometimes("maintenance:commit-cut-off-by-stopped-engine");
#endif
                // Completion may have partially persisted state. Do not let a later
                // write reuse this transaction and report success without committing.
                if (IsStorageFailure(ex)) state.Disk?.RecordWriteFailure("A commit", ex);
                state.CompleteStop(ex, transaction.OwnsStop || state.BeginStop(ex));
                // The engine did not fail: it was closed under this commit, whose confirmation may
                // already be in the log, but whose sync had not begun. After the sync a commit succeeds.
                // A failed write or sync says itself, as an IOException, that the outcome is unknown.
                if (state.ClosedByDispose && !IsStorageFailure(ex)) throw LiteException.CommitCutOff(ex);
                state.ThrowIfInterrupted(ex);
                throw;
            }

            try
            {
                this.CheckpointAfterCommit(state, changed, pages.UnsavedCommit);
            }
            catch (Exception ex)
            {
                // An error here would say that nothing was saved, and a retry would save it twice (#2821).
                // The log keeps the commit until a checkpoint succeeds. A failure that stopped the engine
                // is thrown by its next call.
                if (state.CommitInDoubt(ex, changed, pages.UnsavedCommit))
                {
                    if (context != null) context.Outcome = LiteTransactionState.Indeterminate;
                    // Another thread's failure took a file or lock away from this checkpoint: name that failure.
                    if (ex is ObjectDisposedException) state.ThrowCommitInDoubt(ex);
                    throw;
                }
                // A close that began meanwhile takes the files from this checkpoint and does its own, unless a
                // write or sync failed.
                if (state.ClosedByDispose && state.WriteFailure == null) LOG($"checkpoint after a commit ended by a close: {ex.Message}", "CHECKPOINT");
                else
                {
                    Reachability.Sometimes("maintenance:commit-saved-checkpoint-failed");
                    LOG($"checkpoint after a commit failed: {ex.Message}", "CHECKPOINT");
                    // The stop wraps the cause in advice for the next call on this engine. Another thread's failure
                    // took a file or lock away from this checkpoint: name that failure.
                    var cause = ex is ObjectDisposedException ? state.Failure ?? ex : ex;
                    SharedDiagnostics.CheckpointFailed(_settings, ReferenceEquals(cause, state.Failure) ? cause.InnerException ?? cause : cause);
                }
                UninterruptedLock.HandBack(ex);
            }
        }

        private void CheckpointAfterCommit(EngineState state, bool changed, long unsaved)
        {
            // After another thread's failure stopped the engine, or recorded a failure (also one of a log sync) whose
            // stop is still in progress, nothing more may be written or synced on its handles.
            // A close that began meanwhile does its own checkpoint.
            if (state.Stopped || state.WriteFailure != null || state.Disposed || state.Disk?.LogSyncFailed == true)
            {
                // That failure, or one of the close's checkpoint, can also have taken this commit with it.
                if (changed && state.CommitInDoubt(state.Failure, changed, unsaved)) state.ThrowCommitInDoubt();
                return;
            }

            var checkpointPages = this.CheckpointPages;

            // Like v5, checkpoint only after the logical WAL exceeds the pragma.
            // GetFileLength excludes checksum trailers, alignment padding and journals.
            // Widen before multiplying: large valid pragmas must not wrap negative.
            if (checkpointPages > 0 &&
                (_settings.CheckpointEachCommit ||
                 _disk.GetFileLength(FileOrigin.Log) > ((long)checkpointPages * PAGE_SIZE)))
            {
                _walIndex.TryAutoCheckpoint();
                // It can do nothing, for a close or a failure that began meanwhile.
                if (changed && state.CommitInDoubt(state.Failure, changed, unsaved)) state.ThrowCommitInDoubt();
            }
        }

        /// <summary>
        /// Roll back after <paramref name="failure"/>, which the caller throws: a failure of the rollback stops
        /// the engine, whose next call throws it, and is attached.
        /// </summary>
        private void RollbackAfterFailure(TransactionService transaction, Exception failure)
        {
            try { this.RollbackAndReleaseTransaction(transaction); }
            catch (Exception cleanup) { failure.Attach(SecondaryFailure.StatementRollback, cleanup); }
        }

        private void RollbackAndReleaseTransaction(TransactionService transaction)
        {
            var context = TransactionContext.For(this);
            if (context != null) context.Outcome = LiteTransactionState.Failed;
            try
            {
                transaction.Rollback();
                if (context != null) context.Outcome = LiteTransactionState.RolledBack;
                _monitor.ReleaseTransaction(transaction);
            }
            catch (Exception ex)
            {
                if (IsStorageFailure(ex)) _state.Disk?.RecordWriteFailure("A rollback", ex);
                _state.Stop(ex);
                if (_state.ClosedUnderCall(ex)) throw LiteException.CallCutOff(ex);
                _state.ThrowIfInterrupted(ex);
                throw;
            }
        }
    }
}
