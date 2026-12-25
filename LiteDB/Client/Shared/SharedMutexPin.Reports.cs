using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// Who raises what failed while the holder closed (<see cref="CloseReports"/>). A listener is application code and
    /// may want a lock of the thread that waits for this pin, for example in <c>Dispose</c>. So it never runs on the
    /// holder while somebody waits: the waiting thread raises the reports itself, after the wait.
    /// </summary>
    internal sealed partial class SharedMutexPin
    {
        private List<CloseReports.Report> _reports;
        private int _waiters;

        /// <summary>
        /// Wait up to <paramref name="timeout"/> until the holder has closed, released the mutex and
        /// (a writer tenure) its participant reference. Unlike <see cref="WaitReleased"/> it throws
        /// nothing: the close error of a pin that ended on its own is not this caller's.
        /// </summary>
        public bool WaitEnded(TimeSpan timeout)
        {
            Interlocked.Increment(ref _waiters);
            try { return UninterruptedLock.Wait(_released, timeout); }
            finally { this.EndWait(); }
        }

        /// <summary>Wait until the holder closed the engine and released the mutex.</summary>
        public void WaitReleased()
        {
            Interlocked.Increment(ref _waiters);
            try { UninterruptedLock.Wait(_released); }
            finally { this.EndWait(); }
            if (_error != null) ExceptionDispatchInfo.Capture(_error).Throw();
        }

        // The count goes down before the look at the event, and the holder sets the event before its look at the
        // count: one of the two always takes the reports.
        private void EndWait()
        {
            Interlocked.Decrement(ref _waiters);
            if (_released.IsSet) CloseReports.Raise(Interlocked.Exchange(ref _reports, null));
        }

        /// <summary>On the holder, after its last step: let the waiters go on.</summary>
        private void SetReleased(CloseReports.Scope reports)
        {
            _reports = reports.Take();
            UninterruptedLock.Set(_released);
            if (Interlocked.CompareExchange(ref _waiters, 0, 0) == 0) CloseReports.Raise(Interlocked.Exchange(ref _reports, null));
        }
    }
}
