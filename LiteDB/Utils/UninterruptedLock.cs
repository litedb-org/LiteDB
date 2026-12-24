using System;
using System.Threading;

namespace LiteDB.Utils
{
    /// <summary>
    /// A lock for a path that must not be skipped (a finally, a close): an interrupted thread takes it too,
    /// and gets its interrupt back when it leaves. An ordinary lock that has to wait throws instead, and
    /// what it protects never happens: whoever waits for that waits for ever.
    /// </summary>
    internal readonly struct UninterruptedLock : IDisposable
    {
        private readonly object _gate;
        private readonly bool _interrupted;

        private UninterruptedLock(object gate, bool interrupted)
        {
            _gate = gate;
            _interrupted = interrupted;
        }

        internal static UninterruptedLock Enter(object gate)
        {
            var interrupted = false;
            while (true)
            {
                try
                {
                    Monitor.Enter(gate);
                    return new UninterruptedLock(gate, interrupted);
                }
                catch (ThreadInterruptedException)
                {
                    interrupted = true;
                }
            }
        }

        public void Dispose()
        {
            Monitor.Exit(_gate);
            if (_interrupted) Thread.CurrentThread.Interrupt();
        }
    }
}
