using System;
using System.Threading;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// For cleanup that cannot stop halfway: an interrupt of this thread does not end a wait whose
    /// result the next step needs. It is given back to the thread when the cleanup is over.
    /// </summary>
    internal sealed class DeferredInterrupt : IDisposable
    {
        private bool _isInterrupted;

        /// <summary>Run <paramref name="wait"/>, and again after each interrupt, until it returns or fails.</summary>
        public void Wait(Action wait)
        {
            while (true)
            {
                try
                {
                    wait();
                    return;
                }
                catch (ThreadInterruptedException)
                {
                    _isInterrupted = true;
                }
            }
        }

        public void Dispose()
        {
            if (_isInterrupted) Thread.CurrentThread.Interrupt();
        }
    }
}
