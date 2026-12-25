#if NET8_0_OR_GREATER
using System;
using System.Threading;
using System.Collections.Generic;
using LiteDB.Utils;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    // Advisory requests never grant storage access. Main + the real WRITE byte do.
    // Each process publishes exactly one local request; renewed leases make
    // long waits live, while a killed requester disappears after ExpiryMilliseconds.
    internal sealed class SharedWriterRequests
    {
        internal const int ExpiryMilliseconds = 100;
        private readonly SharedMemoryAuthority _authority;
        private readonly object _gate = new object();
        private readonly LinkedList<Lease> _queue = new LinkedList<Lease>();
        private long _ticket;
        private Timer _renewal;
        private Exception _failure;
        internal SharedWriterRequests(SharedMemoryAuthority authority) => _authority = authority;
        internal bool Pending { get { using (UninterruptedLock.Enter(_gate)) return _queue.Count != 0; } }

        internal IDisposable Enter(Func<bool> cancelled = null)
        {
            var lease = new Lease(this);
            try
            {
                using (UninterruptedLock.Enter(_gate))
                {
                    lease.Node = _queue.AddLast(lease);
                    while (!ReferenceEquals(_queue.First.Value, lease))
                    {
                        RefuseCancelled(cancelled);
                        var remaining = TransactionWaitBudget.Remaining(TimeSpan.FromMilliseconds(20));
                        if (remaining <= TimeSpan.Zero) throw LiteException.LockTimeout("Shared request queue", TransactionWaitBudget.Timeout(TimeSpan.FromSeconds(60)));
                        TransactionWaitBudget.Wait(_gate, remaining < TimeSpan.FromMilliseconds(20) ? remaining : TimeSpan.FromMilliseconds(20));
                    }
                    RefuseCancelled(cancelled);
                    Publish();
                    _renewal = SharedBackground.CreateTimer(Renew, null, TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(25));
                }
                _authority.Map.Wake();
                Stage("request-published");
                while (true)
                {
                    RefuseCancelled(cancelled);
                    using (UninterruptedLock.Enter(_gate))
                    {
                        // An expired published request is renewed before it is admitted. It
                        // keeps its ticket: lapsing means only that its renewal ran late.
                        if (_failure != null) throw new InvalidOperationException("Shared writer request renewal failed.", _failure);
                        Refresh();
                        var now = Environment.TickCount64;
                        Stage("request-sampled");
                        // The peer scan can be preempted past our own expiry
                        // while this gate prevents timer renewal. Renew and scan
                        // again instead of admitting on an expired record.
                        if (IsTurn(now) && _authority.Map.Load(_authority.Block + SharedMemoryLayout.RequestExpiry) >
                            Environment.TickCount64) break;
                    }
                    if (TransactionWaitBudget.Remaining(TimeSpan.FromSeconds(60)) <= TimeSpan.Zero)
                        throw LiteException.LockTimeout("Shared writer request", TransactionWaitBudget.Timeout(TimeSpan.FromSeconds(60)));
                    TransactionWaitBudget.Block(() => Thread.Sleep(1));
                }
                Stage("request-admitted");
                return lease;
            }
            catch { lease.Dispose(); throw; }
        }

        private static void RefuseCancelled(Func<bool> cancelled)
        {
            TransactionBeginScope.Check();
            if (cancelled?.Invoke() == true) throw new ObjectDisposedException("SharedEngine");
        }

        private void Publish()
        {
            _ticket = _authority.Map.Increment(SharedMemoryLayout.RequestSequence);
            if (_ticket <= 0) throw new InvalidOperationException("Shared writer request sequence exhausted.");
            _authority.Map.Store(_authority.Block + SharedMemoryLayout.RequestExpiry,
                Environment.TickCount64 + ExpiryMilliseconds);
            _authority.Map.Store(_authority.Block + SharedMemoryLayout.TenureRequest, _ticket);
        }

        private void Refresh()
        {
            if (_authority.Map.Load(_authority.Block + SharedMemoryLayout.RequestExpiry) <= Environment.TickCount64)
            {
                // A lapsed record belongs to a requester that is still waiting: its renewal ran
                // late (a starved thread pool, a paused process). It is the same request, so it
                // keeps the ticket its publication took and with it its place among the requests
                // that are still waiting. Peers admitted while it was lapsed stay admitted; younger
                // ones that are not yet admitted wait for it again. A dead requester never gets
                // here, so its record stays expired and stops counting. Only this request's own
                // ticket, still in its own block, is revived; anything else takes a fresh one.
                if (_authority.Map.Load(_authority.Block + SharedMemoryLayout.TenureRequest) == _ticket)
                    _authority.Map.Store(_authority.Block + SharedMemoryLayout.RequestExpiry,
                        Environment.TickCount64 + ExpiryMilliseconds);
                else
                    Publish();
                // Wake the holder as the first publication did, so the revived record does not
                // wait for the holder's timed wait. Without this wake it is still found within one
                // un-pressured wait (20 ms), or on macOS when the holder's thread-pool timer runs;
                // no test tells the two apart.
                _authority.Map.Wake();
            }
            else
                _authority.Map.Store(_authority.Block + SharedMemoryLayout.RequestExpiry,
                    Environment.TickCount64 + ExpiryMilliseconds);
        }

        private void Renew(object unused)
        {
#if DEBUG || TESTING
            var stall = StallRenewal;
            if (stall != null)
            {
                Reachability.FaultPoint("StallRenewal");
                if (stall()) return;
            }
#endif
            using (UninterruptedLock.Enter(_gate))
            {
                if (_ticket == 0) return;
                try { Refresh(); }
                catch (Exception ex)
                {
                    // Timer callbacks cannot surface failures on the application
                    // thread. Withdraw priority and let its waiting call report it.
                    Retire();
                    // Observing failure also promises that published priority is
                    // gone; never expose a timer error ahead of its withdrawal.
                    Volatile.Write(ref _failure, ex);
                }
            }
        }

        private bool IsTurn(long now)
        {
            for (var slot = 0; slot < _authority.Header.Processes; slot++)
            {
                if (slot == _authority.Slot) continue;
                var block = SharedMemoryLayout.Blocks + (long)slot * _authority.Header.Stride;
                var ticket = _authority.Map.Load(block + SharedMemoryLayout.TenureRequest);
                if (ticket > 0 && ticket < _ticket && _authority.Map.Load(block) == 1 &&
                    Unexpired(block, now)) return false;
            }
            return true;
        }

        private bool Unexpired(long block, long now)
        {
            var expiry = _authority.Map.Load(block + SharedMemoryLayout.RequestExpiry);
            // Load expiry before sampling the upper bound: a peer can legitimately
            // renew after our caller sampled now and was descheduled.
            return expiry > now && expiry - Environment.TickCount64 <= ExpiryMilliseconds;
        }

        internal bool HasPressure(long now)
        {
            if (Pending) return true;
            for (var slot = 0; slot < _authority.Header.Processes; slot++)
            {
                if (slot == _authority.Slot) continue;
                var block = SharedMemoryLayout.Blocks + (long)slot * _authority.Header.Stride;
                if (_authority.Map.Load(block) != 1) continue;
                // Expired/dead requests never reserve a turn. Attachment alone is
                // not pressure: every blocking wait for main publishes a request
                // first, so a participant that asked for nothing is owed no handoff.
                if (_authority.Map.Load(block + SharedMemoryLayout.TenureRequest) > 0 &&
                    Unexpired(block, now)) return true;
            }
            return false;
        }

        private void Exit(Lease lease)
        {
            using (UninterruptedLock.Enter(_gate))
            {
                if (lease.Node == null) return;
                var published = ReferenceEquals(_queue.First, lease.Node);
                _queue.Remove(lease.Node);
                lease.Node = null;
                if (published)
                {
                    // Retire this request even with local waiters. Only their own
                    // publication can establish the next process ticket.
                    Retire();
                    _failure = null;
                }
                Monitor.PulseAll(_gate);
            }
        }

        private void Retire()
        {
            // The caller has the mutex by now, and an exception would replace the pin it is about to return:
            // nobody would give the mutex back.
            UninterruptedLock.Finish(() =>
            {
                Stage("request-retiring");
                _renewal?.Dispose();
            });
            _renewal = null;
            _ticket = 0;
            _authority.Map.Store(_authority.Block + SharedMemoryLayout.TenureRequest, 0);
            _authority.Map.Store(_authority.Block + SharedMemoryLayout.RequestExpiry, 0);
        }

#if DEBUG || TESTING
        internal int WaitingCount { get { using (UninterruptedLock.Enter(_gate)) return _queue.Count; } }
        [ThreadStatic] internal static Action<string> RequestStage;
        // Process-wide (renewal runs on a timer thread): models a requester whose renewal does
        // not run, as in a starved thread pool, so its record lapses while it keeps waiting.
        internal static Func<bool> StallRenewal;
#endif
        [System.Diagnostics.Conditional("DEBUG"), System.Diagnostics.Conditional("TESTING")]
        private static void Stage(string stage)
        {
#if DEBUG || TESTING
            Reachability.FaultPoint("RequestStage");
            RequestStage?.Invoke(stage);
#endif
        }
        private sealed class Lease : IDisposable
        {
            private SharedWriterRequests _requests;
            internal LinkedListNode<Lease> Node;
            internal Lease(SharedWriterRequests requests) => _requests = requests;
            public void Dispose() => Interlocked.Exchange(ref _requests, null)?.Exit(this);
        }
    }
}
#endif
