using System;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class LiteDatabase : ILiteTransactionProvider
    {
        private readonly TransactionHandles _transactionHandles = new TransactionHandles();

#if DEBUG || TESTING
        internal TransactionHandles TransactionHandles => _transactionHandles;
#endif

        /// <summary>
        /// Start an independent synchronous transaction. Use its bound collections; sequential
        /// thread handoff is supported. Disposing an active handle rolls back its changes.
        /// </summary>
        public ILiteTransaction BeginTransaction()
        {
            Utils.Reachability.Sometimes("api:ILiteTransactionProvider.BeginTransaction");
            try { return this.BeginHandle(); }
            catch (ObjectDisposedException) when (_engine is LiteEngine && _transactionHandles.IsClosed)
            {
                // As every other operation of a disposed Direct database.
                var closed = LiteException.EngineDisposed();
                _engine.Report(closed);
                throw closed;
            }
            catch (ObjectDisposedException closed) { _engine.Report(closed); throw; }
        }

        private ILiteTransaction BeginHandle()
        {
            using var begin = _transactionHandles.EnterPending();
            try
            {
                var transaction = TransactionContext.Unbound(() =>
                {
                    if (_engine is LiteEngine engine) return new LiteTransaction(engine, Mapper, _transactionHandles);
                    // Through the lease: a begin obeys its ordering rule, so a released lease never reaches a
                    // connection that another database may since have adopted (Shared linger, design 6.1).
                    if (_engine is SharedConnectionLease lease) return new LiteTransaction(lease.BeginHandle(), Mapper, _transactionHandles);
                    if (_engine is SharedEngine shared) return new LiteTransaction(shared.BeginHandle(), Mapper, _transactionHandles);
                    throw new NotSupportedException("This custom engine does not support transaction handles.");
                });
                if (!_transactionHandles.Register(transaction))
                {
                    var closed = new ObjectDisposedException(nameof(LiteDatabase));
                    try { transaction.Dispose(); }
                    catch (Exception cleanup) { closed.Attach("LiteDB.TransactionCleanupError", cleanup); }
                    throw closed;
                }
                (_engine as LiteEngine)?.CallFailure.Succeeded();
                return transaction;
            }
            catch (Exception error)
            {
                _engine.Report(error);
                _transactionHandles.Abandon();
                throw;
            }
        }

        private void ReleaseAfterClose(Exception failure)
        {
            if (_disposeOnClose) this.ReleaseEngine(failure);
        }

        // The engine is released even when settling the transaction handles threw (Shared linger design
        // v2.3 section 8, D8). A Shared connection is then disposed for real and never parked for another
        // database; the settling failure stays the one reported.
        // Returns whether it was, or throws when nothing had failed before.
        private bool ReleaseEngine(Exception failure)
        {
            if (failure == null) { _engine.Dispose(); return true; }
            try
            {
                if (_engine is Client.Shared.SharedConnectionLease lease) lease.DisposeWithoutParking();
                else _engine.Dispose();
                return true;
            }
            catch (Exception cleanup)
            {
                failure.Attach("LiteDB.EngineDisposeError", cleanup);
                return false;
            }
        }
    }
}
