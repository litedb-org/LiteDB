using System;
using System.Collections.Generic;
using System.Threading;

namespace LiteDB.Engine
{
    internal partial class DiskService
    {
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            var errors = new List<Exception>();
            var delete = false;

            TryAction(() => delete = !_readOnly && _checksums.JournalBytes == 0 && _logFactory.Exists() && _logPool.Writer.Value.Length == 0, errors);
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
            if (delete) TryAction(() => _logFactory.Delete(), errors);
            if (sole != null) TryAction(() => sole.Dispose(), errors);
            TryAction(() => _cache.Dispose(), errors);

            if (errors.Count > 0) throw new AggregateException(errors);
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
