using System;
using System.IO;
using System.Runtime.ExceptionServices;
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
            this.RefuseBesideStoppedRead(_pin);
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
                    // A new inner transaction proves the old one aborted. Take it in one
                    // step like every other end (its leases were replaced just above) and
                    // return its hold while this call still protects the engine and the
                    // new transaction.
                    bool previous;
                    SharedMutexPin previousUse;
                    using (UninterruptedLock.Enter(_transactionEnd))
                    {
                        previous = _transactionRunning;
                        previousUse = _transactionUse;
                        _transactionRunning = false;
                        _transactionUse = null;
                        _transactionCore = null;
                    }
                    if (previous) CloseDatabase(previousUse, hold: true);
                    if (pending != null)
                    {
                        _localTransaction = pending;
                        pending = null;
                    }
                    // Published as one step against every claim (see ReconcileTransaction).
                    using (UninterruptedLock.Enter(_transactionEnd))
                    {
                        _transactionThread = Thread.CurrentThread;
                        _transactionRunning = true;
                        // A pinned transaction keeps the pin until it completes.
                        _transactionUse = use;
                        _transactionCore = _engine;
                        // A new transaction supersedes an unreported loss of this thread's last
                        // one, never another owner's.
                        this.RemoveLostLocked(Thread.CurrentThread);
                    }
                    use?.ToHold();
                }
                // A false join belongs to the surrounding explicit or automatic
                // transaction; its caller owes no completion or mutex recursion.
                else
                {
                    opened = false;
                    CloseDatabase(use);
                }
                return started;
            }
            catch (Exception error)
            {
                if (opened) this.EndCall(use, error);
                throw;
            }
            finally { pending?.Dispose(); }
        }

        public bool Commit() => this.Call(() => CompleteTransaction(commit: true));

        public bool Rollback() => this.Call(() => CompleteTransaction(commit: false), recovers: true);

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
                if (ReportLost(this.TakeLostTransaction(), commit)) return false;
                // A Dispose that has not ended the transaction yet also keeps its own thread out.
                if (!_transactionRunning || !commit || Volatile.Read(ref _disposed) != 0) return this.NothingToComplete(commit);
                Reachability.Sometimes("refusal:shared-commit-foreign-thread");
                throw ForeignTransactionCompletion();
            }

            Exception failure = null;
            var failed = false;
            var refused = false;
            System.IDisposable waiting = null;
            try
            {
                // Dispose ended the transaction with the connection; a rollback in a catch
                // block must not replace the error it handles.
                using (UninterruptedLock.Enter(_useLock))
                {
                    if (!commit && Volatile.Read(ref _disposed) != 0) return false;
                    this.AdmitLocked();
                }
                RejectAbandonedTransaction();
                // The core may already have discarded the transaction: an implicit abort,
                // or a stopped core, also one a read on another thread stopped, which
                // leaves the transaction to this owner. End it here first. Rolling it
                // back rolls back nothing. A commit of work a stopped core discarded
                // throws that stop's failure, whoever ended the facade transaction and
                // whenever: "my writes are gone" never reads as "nothing to commit".
                try { this.ReconcileTransaction(); }
                catch (Exception cleanup) when (commit)
                {
                    try { ReportLost(this.TakeLostTransaction(), commit); }
                    catch (Exception lost) { lost.Attach(SecondaryFailure.SharedRelease, cleanup); throw; }
                    throw;
                }
                if (ReportLost(this.TakeLostTransaction(), commit)) return false;
                if (!_transactionRunning || _engine == null) return this.NothingToComplete(commit);
                // Read the core once: a retained result released on another thread can
                // reconcile after the inner completion and close it (_engine = null).
                var engine = _engine;
                if (engine == null) return this.NothingToComplete(commit);
                try
                {
                    this.AtOwnershipStage(commit ? "before-commit" : "before-rollback");
                    var result = commit ? engine.Commit() : engine.Rollback();
                    this.ObserveHandleTimeout(engine.HandleTimeout);
                    return result;
                }
                catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_IN_USE)
                {
                    // Refused, not ended: the transaction keeps its hold.
                    refused = true;
                    throw;
                }
                catch (Exception error)
                {
                    failure = error;
                    failed = true;
                    // A failed completion may leave an inner transaction alive.
                    // It must be rolled back by close before this tenure is reused.
                    waiting = pin?.BeginRelease(force: true);
                    throw;
                }
                finally
                {
                    try { if (!refused) this.EndTransaction(releaseHold: true); }
                    catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
                    // This completion reports its own failure.
                    this.TakeLostTransaction();
                }
            }
            catch (Exception error) when (error.Note(out failure)) { throw; }
            finally
            {
                try
                {
                    if (pinned)
                    {
                        this.CloseDatabase(pin);
                        if (failed && this.CanWaitFor(pin)) pin.WaitReleased();
                    }
                    else _owner.Exit();
                }
                catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
                finally { waiting?.Dispose(); }
            }
        }

        /// <summary>
        /// This thread has no transaction to complete. A Dispose may have ended it, or be about to: the pin's
        /// holder does that before it releases the mutex, so the call can get here instead of to the admission that refuses
        /// it. A commit then says so, since its writes are gone (#3212). Rolling back nothing is safe and must
        /// not replace the error a catch block is handling.
        /// </summary>
        private bool NothingToComplete(bool commit)
        {
            // Dispose sets the flag before it ends a transaction, so whoever saw the end also sees the flag.
            if (commit && Volatile.Read(ref _disposed) != 0) throw RefusedAfterDispose();
            return false;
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
                throw ForeignLocalTransaction();
            }
        }

        private static InvalidOperationException ForeignLocalTransaction() =>
            new InvalidOperationException(
                "Another connection (Shared facade) owns the writable transaction on this thread. " +
                "Complete it before using this facade on the same thread.");

        /// <summary>
        /// The terminal transaction transition. The caller owns native main (or
        /// its pin), so no successor can observe half-detached facade state. Capture
        /// each resource before clearing it; stale result cleanup cannot release a
        /// successor's generation. Abandon/dispose already drain native holds.
        /// </summary>
        private void EndTransaction(bool releaseHold, bool waitForStopped = true)
        {
            TransactionClaim claim;
            using (UninterruptedLock.Enter(_transactionEnd)) claim = this.ClaimTransaction();
            this.ReleaseClaim(claim, releaseHold, waitForStopped);
        }

        // Serialises every end of a facade transaction (completion, reconcile,
        // abandon, dispose, pin close, a BeginTrans replacing an aborted one) and the
        // publication of a new one: its state is captured and cleared in one step.
        // On phase 3 this is defence in depth: only the owner thread returns a
        // transaction's hold (CompleteTransaction needs the owner's recursion or pin
        // operation; ReconcileTransaction claims only on the owner thread), so no two
        // claims can both return one hold. Other claimants (Dispose past its bound,
        // a forced or abandoned pin close) return none. It matters once a claimant is
        // not the owner thread: transaction handles (phase 4) end through
        // SharedHandleLease.Dispose on any thread and share the pin's hold count,
        // which carries no identity, so a doubled legacy release would consume a
        // handle's hold. Leaf lock: never take another lock or wait while holding it.
        private readonly object _transactionEnd = new object();

        // The core the running transaction uses; a claim reads its stop even after
        // the core was detached (a forced pin close detaches it before ending).
        private LiteEngine _transactionCore;

        // Under _transactionEnd: each owner thread whose transaction a stopped core
        // discarded, with that stop's failure, until that owner completes or begins.
        // One entry per owner: owners use the facade one after another, and a later
        // owner's loss must not replace an earlier owner's unreported one. Weak keys:
        // an entry never keeps its thread alive, and entries of exited or collected
        // threads (which nobody can report to any more) are dropped on the next change.
        private System.Collections.Generic.List<LostTransaction> _lost;

        private sealed class LostTransaction
        {
            public WeakReference<Thread> Owner;
            public Exception Failure;
        }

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
            var core = _transactionCore;
            if (claim.Running && core != null && core.StorageUncertain)
            {
                // The stopped core discarded this transaction's work; its owner's Commit reports it.
                var owner = _transactionThread;
                if (owner != null)
                {
                    this.RemoveLostLocked(owner);
                    (_lost ??= new System.Collections.Generic.List<LostTransaction>()).Add(new LostTransaction
                    {
                        Owner = new WeakReference<Thread>(owner),
                        Failure = core.StopFailure ?? new IOException(
                            "The explicit transaction was discarded after a storage failure. Dispose and reopen the database before retrying.")
                    });
                }
            }
            _transactionUse = null;
            _transactionRunning = false;
            _transactionThread = null;
            _transactionCore = null;
            return claim;
        }

        /// <summary>The stop failure that discarded this thread's last transaction, once; else null.</summary>
        private Exception TakeLostTransaction()
        {
            using (UninterruptedLock.Enter(_transactionEnd)) return this.RemoveLostLocked(Thread.CurrentThread);
        }

        /// <summary>
        /// Under <see cref="_transactionEnd"/>: remove and return <paramref name="owner"/>'s
        /// pending loss (null if none), dropping entries whose thread exited or was collected.
        /// </summary>
        private Exception RemoveLostLocked(Thread owner)
        {
            if (_lost == null) return null;
            Exception failure = null;
            for (var i = _lost.Count - 1; i >= 0; i--)
            {
                if (!_lost[i].Owner.TryGetTarget(out var thread) || !thread.IsAlive)
                    _lost.RemoveAt(i);
                else if (ReferenceEquals(thread, owner))
                {
                    failure = _lost[i].Failure;
                    _lost.RemoveAt(i);
                }
            }
            if (_lost.Count == 0) _lost = null;
            return failure;
        }

        /// <summary>A lost transaction: a commit throws its failure; a rollback returns true (completed, nothing to roll back).</summary>
        private static bool ReportLost(Exception lost, bool commit)
        {
            if (lost == null) return false;
            if (commit) ExceptionDispatchInfo.Capture(lost).Throw();
            return true;
        }

        /// <summary>
        /// Forget the thread of an ended transaction. Under the claim lock, so it can
        /// never clear the thread a concurrent BeginTrans has just published.
        /// </summary>
        private void ForgetEndedTransactionThread()
        {
            using (UninterruptedLock.Enter(_transactionEnd))
            {
                if (_transactionRunning) return;
                this.AtOwnershipStage("ended-transaction-thread");
                _transactionThread = null;
            }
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
            bool stopped;
            using (UninterruptedLock.Enter(_useLock))
            {
                // A retained reader's Dispose can run after its Read triggered
                // deferred teardown. Hold the same gate as core detachment, so
                // checking the core and ending its transaction form one transition.
                // _transactionEnd stays the leaf lock inside it.
                using (UninterruptedLock.Enter(_transactionEnd))
                {
                    if (!ReferenceEquals(_transactionThread, Thread.CurrentThread)) return;
                    var engine = _engine;
                    if (!_transactionRunning || engine == null) return;
                    stopped = engine.StorageUncertain;
                    if (!stopped && engine.HasActiveTransaction) return;
                    claim = this.ClaimTransaction();
                }
                this.ReleaseClaim(claim, releaseHold: true, waitForStopped: false);
            }
            // Holder teardown takes _useLock. Never wait for it while owning that
            // gate, or while the caller still owes the retained Read admission.
            if (stopped && waitForStopped && claim.Running && claim.Use != null && this.CanWaitFor(claim.Use))
                claim.Use.WaitReleased();
        }

        #endregion
    }
}
