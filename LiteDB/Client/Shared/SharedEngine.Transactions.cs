using System;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        #region Transaction Operations

        public bool BeginTrans() => this.Call(this.BeginTransCore);

        private bool BeginTransCore()
        {
            this.ThrowIfForeignLocalTransaction(writing: true);
            this.ThrowIfCallerRetainsOwnership();
            // A pending admission belongs to this call, not to the old native
            // ownership. Dead-owner cleanup must never release the successor's lease.
            SharedLocalTransactionOwner.Lease pending = null;
            // A callback already executing the current core's transaction joins
            // it before reserving local ownership. A queued lease may itself be
            // waiting for this operation to release main.
            var joining = (_pin?.IsOperatingOn(Thread.CurrentThread) == true || _owner.IsOwnedByCurrentThread) &&
                _engine?.HasActiveTransaction == true;
            if (_localTransactions != null && !joining &&
                !ReferenceEquals(_localTransaction?.Thread, Thread.CurrentThread))
                pending = _localTransactions.Enter(this);

            var use = default(SharedMutexPin);
            var opened = false;

            try
            {
                use = OpenDatabase();
                opened = true;
                var started = _engine.BeginTrans();
                if (started)
                {
                    ReleaseTransactionLease();
                    _transactionLease = SharedTransactionOwnership.Enter(
                        _mutexName, this, Thread.CurrentThread);
                    // A new inner transaction proves the old one aborted. Return its hold
                    // while this call still protects the engine and the new transaction.
                    if (_transactionRunning) CloseDatabase(_transactionUse, hold: true);
                    if (pending != null)
                    {
                        _localTransaction = pending;
                        pending = null;
                    }
                    // Published as one step against every claim (see ReconcileTransaction).
                    lock (_transactionEnd)
                    {
                        _transactionThread = Thread.CurrentThread;
                        _transactionRunning = true;
                        // A pinned transaction keeps the pin until it completes.
                        _transactionUse = use;
                    }
                    use?.ToHold();
                }
                // A false join belongs to the surrounding explicit or automatic
                // transaction; its caller owes no completion or mutex recursion.
                else
                {
                    CloseDatabase(use);
                }
                return started;
            }
            catch
            {
                if (opened)
                {
                    try { this.ReconcileTransaction(); }
                    finally { CloseDatabase(use); }
                }
                throw;
            }
            finally { pending?.Dispose(); }
        }

        public bool Commit() => this.Call(() => CompleteTransaction(commit: true));

        public bool Rollback() => this.Call(() => CompleteTransaction(commit: false));

        private bool CompleteTransaction(bool commit)
        {
            this.ThrowIfForeignLocalTransaction(writing: true);
            // Hold one extra mutex recursion (or pinned operation) throughout
            // completion. A foreign thread must not reach cleanup, even while
            // BeginTrans is publishing.
            var pin = _pin;
            var pinned = pin != null && pin.TryEnter();
            if (!pinned && !_owner.TryEnter(out _))
            {
                // Rolling back nothing is safe and must not replace the error a catch block is handling.
                if (!_transactionRunning || !commit) return false;
                Reachability.Sometimes("refusal:shared-commit-foreign-thread");
                throw ForeignTransactionCompletion();
            }

            var failed = false;
            try
            {
                // Dispose ended the transaction with the connection; a rollback in a catch
                // block must not replace the error it handles.
                lock (_useLock)
                {
                    if (!commit && Volatile.Read(ref _disposed) != 0) return false;
                    this.AdmitLocked();
                }
                RejectAbandonedTransaction();
                // The core may already have discarded the transaction where only this
                // owner can end it (a core stopped by a read on another thread). Rolling
                // that back rolls back nothing, as on the thread that stopped it; a
                // commit still reaches the core and reports the loss.
                if (!commit) this.ReconcileTransaction();
                if (!_transactionRunning || _engine == null) return false;
                try
                {
                    this.AtOwnershipStage(commit ? "before-commit" : "before-rollback");
                    return commit ? _engine.Commit() : _engine.Rollback();
                }
                catch
                {
                    failed = true;
                    // A failed completion may leave an inner transaction alive.
                    // It must be rolled back by close before this tenure is reused.
                    pin?.RequestRelease(force: true);
                    throw;
                }
                finally
                {
                    this.EndTransaction(releaseHold: true);
                }
            }
            finally
            {
                if (pinned)
                {
                    this.CloseDatabase(pin);
                    if (failed && pin.CanWaitFrom(Thread.CurrentThread)) pin.WaitReleased();
                }
                else _owner.Exit();
            }
        }

        private void RejectAbandonedTransaction()
        {
            // Called only while owning the named mutex. A live explicit owner
            // retains a recursion, so acquisition on another thread proves that
            // ownership was abandoned, even if another instance consumed the signal.
            if (!_transactionRunning || ReferenceEquals(_transactionThread, Thread.CurrentThread)) return;
            this.EndTransaction(releaseHold: false);
            _databaseUsers = 0;
            var orphan = _engine;
            _engine = null;
            // The mutex was free since the owner exited, so another process may have
            // committed or checkpointed. This engine's WAL index and cache can be stale:
            // release it without the close checkpoint; the next open recovers the WAL.
            if (orphan != null) this.CloseRetainedCore(orphan, checkpoint: false);
            _handles?.CloseIdle();
            Reachability.Sometimes("refusal:shared-abandoned-transaction");
            throw new LiteException(0, "The explicit transaction owner thread exited. Its uncommitted work was discarded; begin a new transaction on one thread.");
        }

        private static LiteException ForeignTransactionCompletion() =>
            new LiteException(0, "Complete the explicit transaction on the same thread that called BeginTrans; do not await inside it.");

        private void ThrowIfForeignLocalTransaction(bool writing = false)
        {
            if (writing)
                SharedTransactionOwnership.EnsureWriteAllowed(_mutexName, this, Thread.CurrentThread);
            if (_localTransactions?.IsHeldByOther(this, Thread.CurrentThread) == true)
            {
                if (writing) throw LiteException.SameThreadTransaction();
                throw new InvalidOperationException(
                    "Another connection (mapped Shared facade) owns the writable transaction on this thread. " +
                    "Complete it before using this facade on the same thread.");
            }
        }

        /// <summary>
        /// The terminal transaction transition. The caller owns native main (or
        /// its pin), so no successor can observe half-detached facade state. Capture
        /// each resource before clearing it; stale result cleanup cannot release a
        /// successor's generation. Abandon/dispose already drain native holds.
        /// </summary>
        private void EndTransaction(bool releaseHold, bool waitForStopped = true)
        {
            TransactionClaim claim;
            lock (_transactionEnd) claim = this.ClaimTransaction();
            this.ReleaseClaim(claim, releaseHold, waitForStopped);
        }

        // Serialises every end of a facade transaction (completion, reconcile,
        // abandon, dispose, pin close): whoever ends it and on whichever thread,
        // its state is captured and cleared in one step, so its hold is returned once.
        private readonly object _transactionEnd = new object();

        private struct TransactionClaim
        {
            public bool Running;
            public SharedMutexPin Use;
            public SharedLocalTransactionOwner.Lease Local;
            public SharedTransactionOwnership.Lease Shared;
        }

        /// <summary>Under <see cref="_transactionEnd"/>: take the transaction's state and clear it.</summary>
        private TransactionClaim ClaimTransaction()
        {
            var claim = new TransactionClaim
            {
                Use = _transactionUse,
                Local = Interlocked.Exchange(ref _localTransaction, null),
                Shared = Interlocked.Exchange(ref _transactionLease, null),
                Running = _transactionRunning
            };
            this.AtOwnershipStage(claim.Running ? "transaction-claim:running" : "transaction-claim:ended");
            _transactionUse = null;
            _transactionRunning = false;
            _transactionThread = null;
            return claim;
        }

        private void ReleaseClaim(TransactionClaim claim, bool releaseHold, bool waitForStopped)
        {
            try
            {
                if (releaseHold && claim.Running) this.CloseDatabase(claim.Use, hold: true, waitForStopped: waitForStopped);
            }
            finally
            {
                claim.Local?.Dispose();
                claim.Shared?.Dispose();
            }
        }

        private void ReleaseTransactionLease()
        {
            Interlocked.Exchange(ref _transactionLease, null)?.Dispose();
        }

        // Operations can implicitly abort or Stop the core. Reconcile before the
        // operation returns, while its extra native use still protects teardown.
        // A result can be read or released on any thread, also while the owner is
        // inside Commit/Rollback or a failed operation: after the core ended the
        // transaction and before the owner's own EndTransaction. Two rules make that
        // safe. The check and the claim are one step under _transactionEnd, as is
        // every other end, so a reconcile and the completion of the same transaction
        // never both claim it, and a stale check cannot claim a successor. And only
        // a caller that can return the transaction's hold may claim it: a legacy
        // (thread-bound) transaction's hold is its owner's mutex recursion, which
        // SharedMutexOwner.Exit ignores on another thread, so only the owner thread
        // ends it here. The owner's completion, its next operation, or owner-exit
        // cleanup (holder or pin) ends it otherwise.
        private void ReconcileTransaction(bool waitForStopped = true)
        {
            TransactionClaim claim;
            lock (_transactionEnd)
            {
                if (!ReferenceEquals(_transactionThread, Thread.CurrentThread)) return;
                if (!_transactionRunning || _engine == null ||
                    (!_engine.StorageUncertain && _engine.HasActiveTransaction)) return;
                claim = this.ClaimTransaction();
            }
            this.ReleaseClaim(claim, releaseHold: true, waitForStopped);
        }

        #endregion
    }
}
