#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Client.Shared
{
    // Serialized across the operation and holder threads. Budgets start at the first observed pressure,
    // never before this tenure's core is ready and never in the middle of an active transaction or
    // retained streaming result. Pressure seen while the core is still opening starts the budget at
    // Ready: a reopen longer than the budget must not spend it before the first operation.
    internal sealed class SharedWriterTenure : IDisposable
    {
        internal const int TransactionBudget = 8;
        internal const int MillisecondBudget = 1;
        // The longest a holder sleeps without pressure. It bounds a request whose wake was lost
        // (published without a wake, or renewed after expiry) and the detection of owner death.
        internal const int IdleWaitMilliseconds = 20;
        private readonly SharedMemoryAuthority _authority;
        private SharedMemoryReaderTable _table;
        private readonly object _gate = new object();
        private readonly int _transactionBudget, _millisecondBudget;
        private long _pressureAt = -1;
        private int _transactions;
        private bool _ready, _pressured, _queued;
        // Participants that were Ready when this tenure was requested. One that appears later is
        // attaching now: it needs main to validate storage, with or without a request record.
        private readonly HashSet<(long, long)> _known;
        internal SharedWriterTenure(SharedMemoryAuthority authority,
            int transactionBudget = TransactionBudget, int millisecondBudget = MillisecondBudget)
        {
            _authority = authority;
            _known = authority.Requests.Participants();
            _transactionBudget = transactionBudget;
            _millisecondBudget = millisecondBudget;
        }
        internal SharedWriterTenure(SharedMemoryReaderTable table) : this(table.Authority)
        {
            if (!table.TryRetain()) throw new ObjectDisposedException(nameof(SharedMemoryReaderTable));
            _table = table;
        }
        public void Dispose() => Interlocked.Exchange(ref _table, null)?.Release();
        /// <summary>The owner opened and counted its core; budgets may run from now on.</summary>
        internal void Ready()
        {
            lock (_gate)
            {
                _ready = true;
                _transactions = 0;
                _pressureAt = _pressured ? Stopwatch.GetTimestamp() : -1;
            }
        }
        /// <summary>
        /// The holder saw a participant queued at the turnstile, or one that attached during this
        /// tenure. It waits for this tenure whether or not it published a request, so it is
        /// pressure until the tenure ends.
        /// </summary>
        internal void WaiterQueued()
        {
            lock (_gate) _queued = true;
        }
        /// <summary>A participant became Ready after this tenure was requested.</summary>
        internal bool NewParticipant()
        {
            foreach (var participant in _authority.Requests.Participants())
                if (!_known.Contains(participant)) return true;
            return false;
        }
        internal bool ShouldEnd(bool boundary = false)
        {
            lock (_gate)
            {
                // TickCount64 can advance only every ~16 ms on Windows. The
                // one-millisecond tenure budget needs the monotonic performance
                // counter; request lease deadlines still use their own clock.
                var now = Stopwatch.GetTimestamp();
                if (!_queued && !_authority.Requests.HasPressure(Environment.TickCount64))
                {
                    _pressured = false;
                    _pressureAt = -1;
                    _transactions = 0;
                    return false;
                }
                _pressured = true;
                if (!_ready) return false;
                if (_pressureAt < 0) _pressureAt = now;
                if (boundary) _transactions++;
                return _transactions >= _transactionBudget ||
                    Stopwatch.GetElapsedTime(_pressureAt, now).TotalMilliseconds >= _millisecondBudget;
            }
        }
        internal void Wait()
        {
            var observed = _authority.Map.Load(SharedMemoryLayout.WriterWake);
            _authority.Map.ObserveWait("sampled", 0);
            // Recheck pressure after reading the word: a request between the last
            // predicate and this read must not be lost by sleeping on its new value.
            int timeout;
            lock (_gate)
            {
                ShouldEnd();
                timeout = _pressured ? _millisecondBudget : IdleWaitMilliseconds;
            }
            _authority.Map.ObserveWait("rechecked", timeout);
            _authority.Map.WaitWake(observed, timeout);
        }
        internal void Wake() => _authority.Map.Wake();
    }
}
#endif
