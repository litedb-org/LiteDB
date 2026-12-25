using System;
using System.Collections.Generic;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            var errors = new List<Exception>();
            var delete = false;

            // Never open the writer only to ask its length: an empty encrypted WAL's writer writes
            // its preamble, which a refused legacy conversion would then leave behind when the name
            // is kept next to attached processes. Without a writer this engine wrote nothing, and
            // the factory reports the same logical length; an open writer may still buffer bytes.
            TryAction(() => delete = !_readOnly && this.IsLogEmpty(), errors);
            // A grouped commit syncs outside the writer's lock, which the look above waited for.
            TryAction(() => Volatile.Read(ref _commitGroup)?.WaitForSync(), errors);
            // One-file Shared with truncation next to attached processes: another process may hold
            // the emptied log open (a cached snapshot, a cached handle) or be attaching. Remove the
            // name only when nobody else is attached, and keep it that way across the delete.
            IDisposable sole = null;
            if (delete && _signals is IWriteAdmissionSignals mapped && mapped.TruncateWithPeers)
            {
                try { sole = mapped.TryEnterTruncate(); }
                catch (Exception ex) when (ex is System.IO.IOException || ex is UnauthorizedAccessException || ex is ObjectDisposedException) { }
                delete = sole != null;
            }
            TryAction(() => _dataPool.Dispose(), errors);
            TryAction(() => _logPool.Dispose(), errors);
#if DEBUG || TESTING
            if (delete) TryAction(() => _state?.BeforeEmptyLogDelete?.Invoke(), errors);
#endif
            if (delete) TryAction(() =>
            {
                if (_state == null) _logFactory.Delete();
                else _state.DeleteEmptyLog(_logFactory.Delete);
            }, errors);
            if (sole != null) TryAction(() => sole.Dispose(), errors);
            TryAction(() => _cache.Dispose(), errors);

            if (errors.Count > 0) throw new AggregateException(errors);
        }

        /// <summary>
        /// Whether the log file has nothing to keep. A commit of another thread can have passed its last
        /// check before this close was announced and not have written yet: wait for its batch, as the
        /// close checkpoint does for a log that is not empty. Batches after it are refused. Otherwise the
        /// commit could be acknowledged between this look and the deletion.
        /// </summary>
        private bool IsLogEmpty()
        {
            // A caller's stream is never deleted, and its callbacks may run inside a batch: no wait then.
            var writer = _logPool.OpensByPath && _logPool.Writer.IsValueCreated ? _logPool.Writer.Value : new object();
            using (UninterruptedLock.Enter(writer))
            {
                // An incomplete page that is still there was not looked at: an open that refused this log keeps the file.
                // One page of an encrypted log is only its salt and password check: such a log
                // is empty and goes, whoever wrote it, or it would refuse every write from now on.
                if (_logTrailingLength != 0 && !_logPool.Writer.IsValueCreated) return false;
                return _checksums.JournalBytes == 0 && _logFactory.Exists() &&
                    (_logPool.Writer.IsValueCreated ? _logPool.Writer.Value.Length : _logFactory.GetLength()) == 0;
            }
        }

        /// <summary>
        /// The cache refuses to go while a page is in use, so a call that was running when the engine
        /// closed releases it when it ends.
        /// </summary>
        internal void DisposeIdleCache()
        {
            if (Volatile.Read(ref _disposed) == 0) return;
            try
            {
                _cache.Dispose();
            }
            catch (InvalidOperationException)
            {
                // Another call still holds a page.
            }
        }

        private static void TryDispose(IDisposable disposable)
        {
            try
            {
                disposable?.Dispose();
            }
            catch
            {
                // Constructor cleanup must preserve the initialization error
                // while still attempting every remaining resource.
            }
        }

        private static void TryAction(Action action, ICollection<Exception> errors)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }
    }
}
