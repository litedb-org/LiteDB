using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.IO;
using System.Threading;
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

            // Storage opened read-only because it cannot be written accepts explicit transactions,
            // as released versions did; writes are still rejected.
            if (_settings.ReadOnly && !_settings.ReadOnlyStorage)
                throw new IOException("Cannot start a transaction in a read-only database.");

            var transacion = _monitor.GetTransaction(true, false, out var isNew);

            if (transacion.OpenCursorCount > 0) throw new LiteException(0, "This thread contains an open cursors/query. Close cursors before Begin()");

            if (isNew) transacion.ExplicitTransaction = true;

            _monitor.ConsumeExplicitAbort();

            LOG(isNew, $"begin trans", "COMMAND");

            return isNew;
        }

        /// <summary>
        /// Persist all dirty pages into LOG file
        /// </summary>
        public bool Commit()
        {
            this.ValidatePublicDispatch();
            _state.Validate();

            var transaction = this.GetTransactionForCompletion(commit: true);

            if (transaction != null)
            {
                // do not accept explicit commit transaction when contains open cursors running
                if (transaction.OpenCursorCount > 0) throw new LiteException(0, "Current transaction contains open cursors. Close cursors before run Commit()");

                if (transaction.State == TransactionState.Active)
                {
                    // A failed safepoint discarded pages this transaction changed: never publish the rest.
                    if (transaction.WriteFailure != null)
                    {
                        try { this.RollbackAndReleaseTransaction(transaction); }
                        finally
                        {
                            var context = TransactionContext.For(this);
                            if (context != null) context.Outcome = LiteTransactionState.Failed;
                        }
                        throw TransactionService.WriteFailed(transaction.WriteFailure);
                    }

                    this.CommitAndReleaseTransaction(transaction);

                    return true;
                }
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

            if (transaction != null && transaction.State == TransactionState.Active)
            {
                this.RollbackAndReleaseTransaction(transaction);

                return true;
            }

            return false;
        }

        /// <summary>
        /// Create (or reuse) a transaction an add try/catch block. Commit transaction if is new transaction
        /// </summary>
        private T AutoTransaction<T>(Func<TransactionService, T> fn) => this.ExecuteAutoTransaction(fn, true);

        private T AutoReadTransaction<T>(Func<TransactionService, T> fn) => this.ExecuteAutoTransaction(fn, false);

        private T ExecuteAutoTransaction<T>(Func<TransactionService, T> fn, bool write)
        {
            _state.Validate();

            if (write && _settings.ReadOnly) throw new IOException("Cannot modify a read-only database.");

            // Without a caller log, changes would only reach the engine-owned volatile WAL:
            // non-writable storage cannot checkpoint it before the engine releases it.
            if (write && _settings.ReadOnlyStorage && _settings.LogStream == null)
                throw new IOException("Cannot modify read-only storage without a caller-supplied writable log stream.");

            if (write) _monitor.EnsureWriteAllowed();
            var transaction = _monitor.GetTransaction(true, false, out var isNew);

            try
            {
                var result = fn(transaction);

                // if this transaction was auto-created for this operation, commit & dispose now
                if (isNew)
                    this.CommitAndReleaseTransaction(transaction);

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

                var context = TransactionContext.For(this);
                if (context != null) context.Outcome = LiteTransactionState.Failed;
                if (_state.Handle(ex) && transaction.State == TransactionState.Active)
                {
                    // Constraint errors can also reveal a pending predecessor.
                    // Establish that dependency before returning the original error.
                    // The wait can be interrupted or fail; the statement's transaction must
                    // still be rolled back and unregistered, or the next write on this thread
                    // would reuse it and be acknowledged without a commit. A dependency
                    // failure then replaces the original error; a rollback failure after it
                    // (on an engine the failure stopped) is attached to it.
                    Exception dependency = null;
                    try { _disk.CompleteCommitTicket(transaction.Pages.CommitTicket); }
                    catch (Exception error) { dependency = error; }
                    if (transaction.Lease.Kind == TransactionOwnerKind.Handle)
                    {
                        try { this.RollbackAndReleaseTransaction(transaction); }
                        catch (Exception cleanup) { (dependency ?? ex).Data["LiteDB.StatementRollback"] = cleanup; }
                        finally { context.Outcome = LiteTransactionState.Failed; }
                    }
                    else
                    {
                        try { this.RollbackAndReleaseTransaction(transaction); }
                        catch (Exception cleanup) when (dependency != null) { dependency.Data["LiteDB.StatementRollback"] = cleanup; }
                    }

                    if (transaction.ExplicitTransaction) _monitor.MarkExplicitAbort();
                    if (dependency != null) ExceptionDispatchInfo.Capture(dependency).Throw();
                }

                throw;
            }
        }

        /// <summary>
        /// A failure of the storage a completion wrote to: it is recorded before the engine stops.
        /// </summary>
        private static bool IsStorageFailure(Exception ex) => ex is IOException;

        private void CommitAndReleaseTransaction(TransactionService transaction)
        {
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
                state.Stop(ex);
                throw;
            }

            // After another thread's failure stopped the engine, or recorded a failure whose stop is
            // still in progress, nothing more may be written or synced on its handles.
            if (state.Stopped || state.WriteFailure != null) return;

            var checkpointPages = this.CheckpointPages;

            // Like v5, checkpoint only after the logical WAL exceeds the pragma.
            // GetFileLength excludes checksum trailers, alignment padding and journals.
            // Widen before multiplying: large valid pragmas must not wrap negative.
            if (checkpointPages > 0 &&
                (_settings.CheckpointEachCommit ||
                 _disk.GetFileLength(FileOrigin.Log) > ((long)checkpointPages * PAGE_SIZE)))
            {
                _walIndex.TryAutoCheckpoint();
            }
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
                throw;
            }
        }
    }
}
