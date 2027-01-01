using System;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Engine
{
    /// <summary>
    /// Provides a timed, reentrant collection write lock whose lease can be
    /// released from another thread when a cursor or transaction is disposed off-thread.
    /// </summary>
    internal sealed class CollectionLock
    {
        private readonly object _sync = new object();
        private Thread _owner;
        private int _depth;

        public bool TryEnter(TimeSpan timeout)
        {
            var elapsed = Stopwatch.StartNew();
            var thread = Thread.CurrentThread;
            lock (_sync)
            {
                while (_owner != null && _owner != thread)
                {
                    var remaining = timeout - elapsed.Elapsed;
                    if (remaining <= TimeSpan.Zero) return false;
                    Monitor.Wait(_sync, remaining);
                }

                _owner = thread;
                _depth++;
                return true;
            }
        }

        public void Exit() => this.Exit(Thread.CurrentThread);

        public void Exit(Thread owner)
        {
            lock (_sync)
            {
                if (_owner != owner || _depth == 0)
                {
                    throw new SynchronizationLockException();
                }

                if (--_depth == 0)
                {
                    _owner = null;
                    Monitor.PulseAll(_sync);
                }
            }
        }
    }
}
