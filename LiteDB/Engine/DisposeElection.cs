using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    /// <summary>
    /// Elects one thread to run a disposal. Competing callers wait until it completes; a failed
    /// disposal elects the next caller, so a retry still runs it. A nested call on the elected
    /// thread (a callback during disposal) returns at once instead of waiting for itself.
    /// </summary>
    internal sealed class DisposeElection
    {
        private readonly object _gate = new object();
        private Thread _owner;
        private bool _completed;

        /// <summary>
        /// Runs <paramref name="dispose"/> when this caller is elected and returns true once it
        /// completed; returns false when another caller completed it or this thread is running it. While another
        /// thread runs it, a caller for which <paramref name="leaves"/> is true returns false too: that disposal waits for it.
        /// Such a caller does not learn of a failure of that disposal.
        /// </summary>
        internal bool Run(System.Action dispose, System.Func<bool> leaves = null)
        {
            if (!this.TryEnter(leaves)) return false;
            var completed = false;
            try
            {
                dispose();
                completed = true;
            }
            finally { this.Exit(completed); }
            return true;
        }

        private bool TryEnter(System.Func<bool> leaves)
        {
            var thread = Thread.CurrentThread;
            using (UninterruptedLock.Enter(_gate))
            {
                if (_owner != null && leaves?.Invoke() == true) return false;
                UninterruptedLock.WaitUntil(_gate, () => _completed || _owner == null || _owner == thread);
                if (_completed || _owner == thread) return false;
                _owner = thread;
                return true;
            }
        }

        private void Exit(bool completed)
        {
            using (UninterruptedLock.Enter(_gate))
            {
                _owner = null;
                _completed |= completed;
                Monitor.PulseAll(_gate);
            }
        }
    }
}
