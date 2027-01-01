using System;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;

namespace LiteDB
{
    public partial class LiteFileStream<TFileId> : Stream
    {
        private readonly StorageGuard _guard;

        /// <summary>
        /// Run storage operations as one: in a transaction of its own, or in that of the caller. A transaction locks
        /// the files before the chunks, like every other storage operation. One that only adds a chunk needs no
        /// lock of the files, unless the transaction goes on.
        /// </summary>
        private void InTransaction(Action work, bool chunksOnly = false)
        {
            _guard.Begin();
            var owned = false;
            try
            {
                owned = _db.BeginTrans();
            }
            catch (LiteException ex) when (ex.ErrorCode == LiteException.TRANSACTION_IN_USE)
            {
                // The caller's transaction has an open query. Every operation joins that transaction.
            }

            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                if (owned && _exclusive)
                    throw new LiteException(0, "File '{0}' was not stored: the source of its content ended the transaction of the upload.", _fileId);

                // An empty update only takes the lock.
                if (!owned || !chunksOnly) _files.Update(Enumerable.Empty<LiteFileInfo<TFileId>>());

                work();

                if (owned && !_db.Commit())
                    throw new LiteException(0, "File '{0}' was not stored: its transaction was ended while it was written.", _fileId);

                return;
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
                if (owned) _guard.Rollback();
            }

            failure.Throw();
        }

        /// <summary>
        /// A custom engine can read the documents of an operation before it begins. Then nothing guards the caller's code.
        /// </summary>
        private void RequireTransaction()
        {
            if (_guard.HasTransaction()) return;
            throw new LiteException(0, "File '{0}' was not stored: its transaction was ended while its record was read or serialized.", _fileId);
        }
    }
}
