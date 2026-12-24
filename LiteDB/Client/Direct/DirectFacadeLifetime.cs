using System;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Client.Direct
{
    // Only file-backed facades are finalizable; custom-stream engines retain
    // their previous lifetime. No operation touches this object.
    internal sealed class DirectFacadeLifetime : IDisposable
    {
        private static DirectFacadeLifetime _pending;
        private static readonly Timer Reaper = CreateReaper();
        private static readonly WaitCallback DrainCallback = _ => Drain();
        private DirectFacadeLifetime _next;
        private DirectProcessHost _host;
        internal TransactionMonitor Owner;
        // The host gave this facade's reference back, or is about to. Set and read under its gate.
        internal bool Released;
        internal DirectFacadeLifetime(DirectProcessHost host, TransactionMonitor owner)
        { _host = host; Owner = owner; }

        private static Timer CreateReaper()
        {
            // The reaper must not retain an ambient request that could root a facade or
            // its database. Finalizer cleanup is published without taking a monitor.
            if (ExecutionContext.IsFlowSuppressed()) return new Timer(_ => Drain(), null, 20, 20);
            using (ExecutionContext.SuppressFlow()) return new Timer(_ => Drain(), null, 20, 20);
        }

        internal static void Drain()
        {
            var pending = Interlocked.Exchange(ref _pending, null);
            while (pending != null)
            {
                var next = pending._next;
                try { pending.ReleaseCore(); }
                catch { /* Abandoned cleanup cannot escape the reaper. */ }
                pending = next;
            }
        }

        public void Dispose()
        {
            this.ReleaseCore();
            GC.SuppressFinalize(this);
        }

        ~DirectFacadeLifetime()
        {
            // Never acquire the host gate or run storage cleanup on the finalizer thread.
            // The lifetime object roots the host until the normal-thread reaper drains it.
            Reachability.Sometimes("maintenance:direct-finalizer-release-queued");
            DirectFacadeLifetime head;
            do
            {
                head = Volatile.Read(ref _pending);
                _next = head;
            }
            while (Interlocked.CompareExchange(ref _pending, this, head) != head);
            GC.KeepAlive(Reaper);
            try { ThreadPool.UnsafeQueueUserWorkItem(DrainCallback, null); }
            catch { /* The timer remains as a bounded fallback when scheduling is unavailable. */ }
        }

        private void ReleaseCore()
        {
            var host = Interlocked.Exchange(ref _host, null);
            if (host == null) return;
            var admitted = false;
            try
            {
                host.Release(this, ref admitted);
            }
            finally
            {
                // A failure before the host admitted this release (an interrupted monitor
                // entry) changed nothing: keep the pointer so a retry or the finalizer
                // releases the reference exactly once. After admission the host owns it.
                if (!admitted) Volatile.Write(ref _host, host);
            }
        }
    }
}
