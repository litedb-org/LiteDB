using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        // A write that ran code of the caller has failed in the current storage operation.
        private bool _guardFailed;

        /// <summary>
        /// Run storage operations as one: in a transaction of its own, or in that of the caller. A transaction locks
        /// the files before the chunks, like every other storage operation. One that only adds a chunk needs no
        /// lock of the files, unless the transaction goes on.
        /// </summary>
        private void InTransaction(Action work, bool chunksOnly = false)
        {
            _guardFailed = false;
            var owned = false;
            try
            {
                owned = _db.BeginTrans();
            }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_IN_USE)
            {
                // The caller's transaction has an open query. Every operation joins that transaction.
            }

            try
            {
                if (owned && _exclusive)
                    throw new LiteException(0, "File '{0}' was not stored: the source of its content ended the transaction of the upload.", _fileId);

                // An empty update only takes the lock.
                if (!owned || !chunksOnly) _files.Update(Enumerable.Empty<LiteFileInfo<TFileId>>());

                work();

                if (owned && !_db.Commit())
                    throw new LiteException(0, "File '{0}' was not stored: its transaction was ended while it was written.", _fileId);
            }
            catch
            {
                if (owned) this.RollbackOwn();
                throw;
            }
        }

        /// <summary>
        /// Run a write that calls code of the caller. A document goes to the engine as a source, which it reads inside
        /// the operation: the mapper cannot end the transaction before the document is written, and store it by itself.
        /// </summary>
        private T Guard<T>(Func<T> write)
        {
            _guardFailed = true;
            var result = write();
            _guardFailed = false;
            return result;
        }

        /// <summary>
        /// Undo a failed storage operation. A failed write has ended its transaction, so one that is open after it was
        /// begun by the code of the caller, which rolled ours back: it stays. The first error is the one to report.
        /// </summary>
        private void RollbackOwn()
        {
            if (this.IsReplaced()) return;
            try { _db.Rollback(); }
            catch (Exception) { }
        }

        /// <summary>
        /// Whether the transaction that is open now is not the one of the failed operation.
        /// </summary>
        internal bool IsReplaced()
        {
            try { return _guardFailed && this.HasTransaction(); }
            catch (Exception) { return false; }
        }

        private bool HasTransaction()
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
        private T RunCallerCode<T>(ILiteCollection<BsonDocument> collection, Func<T> code)
        {
            var result = default(T);
            var ran = false;
            ExceptionDispatchInfo error = null;
            // An update would not read its documents while the collection does not exist.
            try { this.Guard(() => collection.Upsert(Source())); }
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

        /// <summary>
        /// A custom engine can read the documents of an operation before it begins. Then nothing guards the caller's code.
        /// </summary>
        private void RequireTransaction()
        {
            if (this.HasTransaction()) return;
            throw new LiteException(0, "File '{0}' was not stored: its transaction was ended while its record was read or serialized.", _fileId);
        }
    }
}
