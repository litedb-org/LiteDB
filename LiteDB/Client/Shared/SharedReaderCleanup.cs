using System;
using System.Runtime.InteropServices;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    // Only callback-free page/lease state is rooted. The wrapper owns the cursor
    // graph until its finalizer publishes this record; user callbacks in that
    // graph may point back to the wrapper without making it a permanent GC root.
    internal sealed class SharedReaderCleanup : IDisposable
    {
        private static SharedReaderCleanup _pending;
        // Created idle, which needs nothing of the system: a static field that fails stays broken for the process.
        private static readonly Timer Reaper = CreateReaper();
        private static bool _reaping;
        private SharedReaderCleanup _next;
        private readonly IBsonDataReader _reader;
        private readonly Action _release;
        private readonly string _namespace;
        private readonly object _connection;
        private readonly Func<bool> _retains;
        private GCHandle _root;
        private int _disposed;
#if TESTING
        internal Func<WaitCallback, object, bool> DispatchOverride;
        // Pauses the periodic drain only. Taking the gate waits for a timer drain that is
        // already running, so after a pause no timer drain can take a published owner.
        internal static readonly object TimerGate = new object();
        internal static bool TimerPaused;
        [ThreadStatic] internal static Action BeforeReaperStart;
        internal static bool Reaping { get => Volatile.Read(ref _reaping); set => Volatile.Write(ref _reaping, value); }
#endif

        private static Timer CreateReaper()
        {
            // A process-wide reaper must not retain its first caller's ambient
            // ExecutionContext (which can itself contain a facade or request).
            if (ExecutionContext.IsFlowSuppressed()) return new Timer(_ => TimerDrain(), null, Timeout.Infinite, Timeout.Infinite);
            using (ExecutionContext.SuppressFlow()) return new Timer(_ => TimerDrain(), null, Timeout.Infinite, Timeout.Infinite);
        }

        // The first timer of a process starts a thread, which fails while the process has no file handles or
        // memory left. The reader does not need it: only one that is never disposed does. So the next one tries again.
        private static void StartReaper()
        {
            if (Volatile.Read(ref _reaping)) return;
            try
            {
#if TESTING
                Reachability.FaultPoint("BeforeReaperStart");
                BeforeReaperStart?.Invoke();
#endif
                Volatile.Write(ref _reaping, Reaper.Change(20, 20));
            }
            catch (Exception ex) { UninterruptedLock.HandBack(ex); }
        }

        private static void TimerDrain()
        {
#if TESTING
            using (UninterruptedLock.Enter(TimerGate)) if (!TimerPaused) Drain();
#else
            Drain();
#endif
        }

        internal SharedReaderCleanup(IBsonDataReader reader, Action release,
            string ns = null, object connection = null, Func<bool> retains = null, System.IO.FileStream[] leaseFiles = null)
        {
            _reader = reader;
            _release = release;
            _namespace = ns;
            _connection = connection;
            _retains = retains;
            _root = GCHandle.Alloc(new object[] { SharedReaderResources.Preserve(reader), leaseFiles });
            StartReaper();
        }

        // Finalizer thread: no disposal, monitor, I/O, callbacks or scheduler wait.
        internal void Abandon()
        {
            SharedReaderCleanup head;
            do
            {
                head = Volatile.Read(ref _pending);
                _next = head;
            }
            while (Interlocked.CompareExchange(ref _pending, this, head) != head);
        }

        internal static void Drain()
        {
            var pending = Interlocked.Exchange(ref _pending, null);
            while (pending != null)
            {
                var next = pending._next;
                pending._next = null;
                // A release can block on a connection gate or file I/O. Dispatch
                // every owner independently so it cannot strand the rest of this
                // batch. Do not flow a draining caller's ambient context either.
                if (!TryDispatch(pending))
                {
                    // Keep the resource root and retry on the existing periodic timer.
                    // Framework can return false after queueing; Dispose's atomic
                    // guard makes a later duplicate callback harmless.
                    pending.Abandon();
                }
                pending = next;
            }
        }

        private static bool TryDispatch(SharedReaderCleanup owner)
        {
            try
            {
#if TESTING
                Reachability.FaultPoint("DispatchOverride");
                var dispatch = owner.DispatchOverride;
                if (dispatch != null) return dispatch(Reap, owner);
#endif
                return ThreadPool.UnsafeQueueUserWorkItem(Reap, owner);
            }
            catch (Exception) { return false; }
        }

        private static void Reap(object state)
        {
            try
            {
                Reachability.Sometimes("maintenance:shared-abandoned-reader-cleanup");
                ((SharedReaderCleanup)state).Dispose();
            }
            catch (Exception) { /* Abandoned cleanup cannot escape the worker. */ }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            using var reports = CloseReports.Defer();
            try
            {
                if (_retains == null) Close();
                else using (SharedCallFrames.Enter(_namespace, _connection, _retains)) Close();
            }
            finally { _root.Free(); }
        }

        private void Close()
        {
            var ends = new CleanupSteps();
            ends.Run(_reader.Dispose);
            ends.Run(_release);
            ends.ThrowFirst();
        }
    }
}
