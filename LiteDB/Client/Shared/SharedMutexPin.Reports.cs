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
        private readonly object _reportGate = new object();
        private List<CloseReports.Report> _reports;
        private int _waiters;

        /// <summary>
        /// <see cref="RequestRelease"/> of a thread that waits for it before it ends the returned scope. The holder may
        /// finish before that wait begins: also then the reports are this thread's.
        /// </summary>
        public IDisposable BeginRelease(bool force)
        {
            var waiting = new Waiting(this);
            this.RequestRelease(force);
            return waiting;
        }

        /// <summary>
        /// Wait up to <paramref name="timeout"/> until the holder has closed, released the mutex and
        /// (a writer tenure) its participant reference. Unlike <see cref="WaitReleased"/> it throws
        /// nothing: the close error of a pin that ended on its own is not this caller's.
        /// </summary>
        public bool WaitEnded(TimeSpan timeout)
        {
            using (new Waiting(this)) return UninterruptedLock.Wait(_released, timeout);
        }

        /// <summary>Wait until the holder closed the engine and released the mutex.</summary>
        public void WaitReleased()
        {
            using (new Waiting(this)) UninterruptedLock.Wait(_released);
            if (_error == null) return;
            _reported = true;
            ExceptionDispatchInfo.Capture(_error).Throw();
        }

        /// <summary>
        /// On the holder, after its last step: let the waiters go on. Without a waiter the holder raises the reports,
        /// at once: a Dispose that finds the pin released may return and end the process.
        /// </summary>
        private void SetReleased(CloseReports.Scope reports)
        {
            List<CloseReports.Report> mine;
            var closed = reports.Take();
            using (UninterruptedLock.Enter(_reportGate))
            {
                _reports = closed;
                UninterruptedLock.Set(_released);
                mine = _waiters == 0 ? this.TakeReportsLocked() : null;
            }
            if (mine == null) return;
            // No interrupt of the application can wait on this thread, so nothing is looked for first.
            foreach (var report in mine) report.Raise();
        }

        private List<CloseReports.Report> TakeReportsLocked()
        {
            var reports = _reports;
            _reports = null;
            return reports;
        }

        /// <summary>One thread that waits, or is about to.</summary>
        private sealed class Waiting : IDisposable
        {
            private SharedMutexPin _pin;

            internal Waiting(SharedMutexPin pin)
            {
                _pin = pin;
                using (UninterruptedLock.Enter(pin._reportGate)) pin._waiters++;
            }

            public void Dispose()
            {
                var pin = Interlocked.Exchange(ref _pin, null);
                if (pin == null) return;
                List<CloseReports.Report> mine;
                using (UninterruptedLock.Enter(pin._reportGate))
                {
                    pin._waiters--;
                    mine = pin._released.IsSet ? pin.TakeReportsLocked() : null;
                }
                CloseReports.Raise(mine);
            }
        }
    }
}
