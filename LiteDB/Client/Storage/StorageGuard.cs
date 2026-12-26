using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace LiteDB
{
    /// <summary>
    /// The transaction of a storage operation while code of the caller runs in it, which can end it and begin another.
    /// </summary>
    internal sealed class StorageGuard
    {
        private readonly ILiteDatabase _db;

        // A write that ran code of the caller has failed in the current storage operation.
        private bool _failed;

        internal StorageGuard(ILiteDatabase db) => _db = db;

        internal void Begin() => _failed = false;

        /// <summary>
        /// Run a write that calls code of the caller. A document goes to the engine as a source, which it reads inside
        /// the operation: the mapper cannot end the transaction before the document is written, and store it by itself.
        /// </summary>
        internal T Write<T>(Func<T> write)
        {
            _failed = true;
            try
            {
                var result = write();
                _failed = false;
                return result;
            }
            catch (ThreadInterruptedException)
            {
                // Perhaps before the write began, in a wait for the database.
                _failed = false;
                throw;
            }
        }

        /// <summary>
        /// Undo a failed storage operation, unless its transaction is gone and another one is open. The first error is
        /// the one to report.
        /// </summary>
        internal void Rollback()
        {
            if (this.IsReplaced()) return;
            try { _db.Rollback(); }
            catch (Exception) { }
        }

        /// <summary>
        /// Whether the transaction that is open now is not the one of the failed operation. A failed write has ended its
        /// transaction, so one that is open after it was begun by the code of the caller. Another engine than ours can
        /// fail before its write begins, which tells nothing.
        /// </summary>
        internal bool IsReplaced()
        {
            try { return _failed && _db is LiteDatabase db && db.EndsFailedTransactions && this.HasTransaction(); }
            catch (Exception) { return false; }
        }

        internal bool HasTransaction()
        {
            try { if (!_db.BeginTrans()) return true; }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_IN_USE) { return true; }
            _db.Rollback();
            return false;
        }

        /// <summary>
        /// The mapper and the ReadTransform run code of the caller, which could end the transaction: each write after
        /// that would be stored by itself. So they run inside a write operation. It refuses a Commit, and it
        /// fails when its transaction was rolled back. An error of the caller's code alone leaves the transaction usable.
        /// </summary>
        internal T RunCallerCode<T>(ILiteCollection<BsonDocument> collection, Func<T> code)
        {
            var result = default(T);
            var ran = false;
            ExceptionDispatchInfo error = null;
            // An update would not read its documents while the collection does not exist.
            try { this.Write(() => collection.Upsert(Source())); }
            // An error that ended the transaction too is the one to report.
            catch (Exception) when (error != null) { }
            error?.Throw();
            if (!ran) throw new LiteException(0, "The database did not read the documents of a write operation.");
            return result;

            IEnumerable<BsonDocument> Source()
            {
                ran = true;
                try { result = code(); }
                catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); }
                yield break;
            }
        }
    }
}
