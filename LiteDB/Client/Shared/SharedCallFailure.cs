using System;
using System.Threading;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The error that the last failed call or read of a Shared connection, or of a transaction handle, threw on each thread, until one of them succeeds
    /// there. While it leaves a loop or using block, the results of that block end: what their end fails with must not
    /// replace it (#2803). A result that ends on another thread reports its own error.
    /// </summary>
    internal sealed class SharedCallFailure
    {
        // Made by the first failure: a connection without one pays a single read for each call. Weak: the runtime keeps an
        // error that is on its way, but one that refers to the connection would keep both as long as the thread lives.
        private ThreadLocal<WeakReference<Exception>> _last;

        internal void Failed(Exception error)
        {
            var last = Volatile.Read(ref _last);
            if (last == null)
            {
                var created = new ThreadLocal<WeakReference<Exception>>();
                last = Interlocked.CompareExchange(ref _last, created, null) ?? created;
            }
            last.Value = new WeakReference<Exception>(error);
        }

        /// <summary>The caller went on: its error is history.</summary>
        internal void Succeeded()
        {
            var last = Volatile.Read(ref _last);
            if (last?.Value != null) last.Value = null;
        }

        /// <summary>The error that can still be on its way through the code of this thread, or null.</summary>
        internal Exception Current => Volatile.Read(ref _last)?.Value is WeakReference<Exception> last && last.TryGetTarget(out var error) ? error : null;
    }
}
