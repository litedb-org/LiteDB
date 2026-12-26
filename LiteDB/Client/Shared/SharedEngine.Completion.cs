using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        public bool Commit() => this.Call(() => CompleteTransaction(commit: true));

        public bool Rollback() => this.Call(() => CompleteTransaction(commit: false));

        private bool CompleteTransaction(bool commit)
        {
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
                if (!_transactionRunning || _engine == null) return false;
                var ended = true;
                try { return commit ? _engine.Commit() : _engine.Rollback(); }
                catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_IN_USE)
                {
                    // Refused, not ended: the transaction keeps its hold.
                    ended = false;
                    throw;
                }
                finally
                {
                    if (ended)
                    {
                        var use = _transactionUse;
                        _transactionUse = null;
                        _transactionRunning = false;
                        CloseDatabase(use, hold: true);
                    }
                }
            }
            finally
            {
                if (pinned) pin.Exit(hold: false);
                else _owner.Exit();
            }
        }
    }
}
