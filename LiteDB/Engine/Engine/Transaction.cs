using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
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
            _state.Validate();

            // Storage opened read-only because it cannot be written accepts explicit transactions,
            // as released versions did; writes are still rejected.
            if (_settings.ReadOnly && !_settings.ReadOnlyStorage)
                throw new IOException("Cannot start a transaction in a read-only database.");

            var transacion = this.AdmitTransaction(out var isNew);

            if (transacion.OpenCursorCount > 0) throw new LiteException(LiteException.TRANSACTION_IN_USE, "This thread contains an open cursors/query. Close cursors before Begin()");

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
            _state.Validate();

            var transaction = this.GetTransactionForCompletion(commit: true);

            if (transaction != null)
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
                        this.RollbackAndReleaseTransaction(transaction);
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

        private TransactionService AdmitTransaction(out bool isNew)
        {
            try
            {
                return _monitor.GetTransaction(true, false, out isNew);
            }
            catch (Exception ex)
            {
                _state.ThrowIfInterrupted(ex);
                throw;
            }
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

            var transaction = this.AdmitTransaction(out var isNew);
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
                    this.CommitAndReleaseTransaction(transaction);

                return result;
            }
            catch(Exception ex)
            {
                failure = NestingGuard.Capture(ex);

                if (state.Handle(ex) && transaction.State == TransactionState.Active)
                {
                    this.RollbackAndReleaseTransaction(transaction);

                    if (transaction.ExplicitTransaction) _monitor.MarkExplicitAbort();
                }

                failure = _state.ReplaceInterrupted(failure);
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
            var state = _state;
            try
            {
                transaction.Commit();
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
                state.ThrowIfInterrupted(ex);
                throw;
            }

            // After another thread's failure stopped the engine, or recorded a failure whose stop is
            // still in progress, nothing more may be written or synced on its handles.
            if (state.Stopped || state.WriteFailure != null) return;

            var checkpointPages = this.CheckpointPages;

            // try checkpoint when finish transaction and log file are bigger than checkpoint pragma value (in pages)
            if (checkpointPages > 0 &&
                _disk.GetFileLength(FileOrigin.Log) >= ((long)checkpointPages * PAGE_SIZE))
            {
                _walIndex.TryAutoCheckpoint();
            }
        }

        private void RollbackAndReleaseTransaction(TransactionService transaction)
        {
            try
            {
                transaction.Rollback();
                _monitor.ReleaseTransaction(transaction);
            }
            catch (Exception ex)
            {
                if (IsStorageFailure(ex)) _state.Disk?.RecordWriteFailure("A rollback", ex);
                _state.Stop(ex);
                _state.ThrowIfInterrupted(ex);
                throw;
            }
        }
    }
}
