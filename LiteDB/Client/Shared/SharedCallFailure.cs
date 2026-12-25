using System;
using System.Threading;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// The error that the last failed call of a Shared connection threw, until a call of the connection succeeds. While
    /// it leaves a loop or using block, the results of that block end: what their end fails with must not replace it
    /// (#2803). One is kept, for the thread that got it: a result that ends on another thread reports its own error.
    /// </summary>
    internal sealed class SharedCallFailure
    {
        private Entry _last;

        private sealed class Entry
        {
            internal Thread Thread;
            internal Exception Error;
        }

        internal void Failed(Exception error) =>
            Volatile.Write(ref _last, new Entry { Thread = Thread.CurrentThread, Error = error });

        /// <summary>The caller went on: its error is history.</summary>
        internal void Succeeded()
        {
            if (this.Current != null) Volatile.Write(ref _last, null);
        }

        /// <summary>The error that can still be on its way through the code of this thread, or null.</summary>
        internal Exception Current
        {
            get
            {
                var last = Volatile.Read(ref _last);
                return ReferenceEquals(last?.Thread, Thread.CurrentThread) ? last?.Error : null;
            }
        }
    }
}
