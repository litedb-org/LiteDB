using System.Threading;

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
        /// completed; returns false when another caller completed it or this thread is running it.
        /// </summary>
        internal bool Run(System.Action dispose)
        {
            if (!this.TryEnter()) return false;
            var completed = false;
            try
            {
                dispose();
                completed = true;
            }
            finally { this.Exit(completed); }
            return true;
        }

        private bool TryEnter()
        {
            lock (_gate)
            {
                while (true)
                {
                    if (_completed) return false;
                    if (_owner == null)
                    {
                        _owner = Thread.CurrentThread;
                        return true;
                    }
                    if (_owner == Thread.CurrentThread) return false;
                    Monitor.Wait(_gate);
                }
            }
        }

        private void Exit(bool completed)
        {
            // Waiters hold the gate only briefly; an interrupt must not leave the election owned.
            var interrupted = false;
            var taken = false;
            try
            {
                while (!taken)
                {
                    try { Monitor.Enter(_gate, ref taken); }
                    catch (ThreadInterruptedException) { interrupted = true; }
                }
                _owner = null;
                _completed |= completed;
                Monitor.PulseAll(_gate);
            }
            finally
            {
                if (taken) Monitor.Exit(_gate);
                if (interrupted) Thread.CurrentThread.Interrupt();
            }
        }
    }
}
