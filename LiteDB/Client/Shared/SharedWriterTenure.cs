#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Threading;

namespace LiteDB.Client.Shared
{
    // Serialized across the operation and holder threads. Budgets start at the first observed pressure,
    // never in the middle of an active transaction or retained streaming result.
    internal sealed class SharedWriterTenure : IDisposable
    {
        internal const int TransactionBudget = 8;
        internal const int MillisecondBudget = 1;
        private readonly SharedMemoryAuthority _authority;
        private SharedMemoryReaderTable _table;
        private readonly object _gate = new object();
        private readonly int _transactionBudget, _millisecondBudget;
        private long _pressureAt = -1;
        private int _transactions;
        private bool _ready, _pressured, _firstBoundary = true;
        // Probe: the reopened core is ready; with budget-from-ready the budget starts no earlier than here.
        internal void Ready()
        {
            lock (_gate)
            {
                _ready = true;
                if (_pressureAt >= 0)
                    LiteDB.Utils.TenureProbe.Add("tenure.budget-used-before-ready", Stopwatch.GetTimestamp() - _pressureAt);
                if (!LiteDB.Utils.TenureProbe.BudgetFromReady) return;
                _pressureAt = -1;
                _transactions = 0;
            }
        }
        internal SharedWriterTenure(SharedMemoryAuthority authority,
            int transactionBudget = TransactionBudget, int millisecondBudget = MillisecondBudget)
        {
            _authority = authority;
            _transactionBudget = LiteDB.Utils.TenureProbe.TransactionBudget;
            _millisecondBudget = LiteDB.Utils.TenureProbe.MillisecondBudget;
        }
        internal SharedWriterTenure(SharedMemoryReaderTable table) : this(table.Authority)
        {
            if (!table.TryRetain()) throw new ObjectDisposedException(nameof(SharedMemoryReaderTable));
            _table = table;
        }
        public void Dispose() => Interlocked.Exchange(ref _table, null)?.Release();
        internal bool ShouldEnd(bool boundary = false)
        {
            lock (_gate)
            {
                // TickCount64 can advance only every ~16 ms on Windows. The
                // one-millisecond tenure budget needs the monotonic performance
                // counter; request lease deadlines still use their own clock.
                var now = Stopwatch.GetTimestamp();
                if (!_authority.Requests.HasPressure(Environment.TickCount64))
                {
                    _pressureAt = -1;
                    _transactions = 0;
                    _pressured = false;
                    return false;
                }
                _pressured = true;
                if (LiteDB.Utils.TenureProbe.BudgetFromReady && !_ready) return false;
                if (_pressureAt < 0) _pressureAt = now;
                if (boundary) _transactions++;
                var byCount = _transactions >= _transactionBudget;
                var byTime = Stopwatch.GetElapsedTime(_pressureAt, now).TotalMilliseconds >= _millisecondBudget;
                if (boundary)
                {
                    if (_firstBoundary)
                    {
                        LiteDB.Utils.TenureProbe.Add("tenure.first-boundary.since-pressure", now - _pressureAt);
                        if (byCount || byTime) LiteDB.Utils.TenureProbe.Hit("tenure.ended-at-first-boundary");
                    }
                    _firstBoundary = false;
                    if (byCount) LiteDB.Utils.TenureProbe.Hit("tenure.boundary-end.operation-budget");
                    else if (byTime) LiteDB.Utils.TenureProbe.Hit("tenure.boundary-end.time-budget");
                }
                return byCount || byTime;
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
                timeout = _pressured ? MillisecondBudget : 20;
            }
            _authority.Map.ObserveWait("rechecked", timeout);
            var waitStart = LiteDB.Utils.TenureProbe.Now();
            _authority.Map.WaitWake(observed, timeout);
            LiteDB.Utils.TenureProbe.Time(timeout == 20 ? "holder.wait-20ms" : "holder.wait-1ms", waitStart);
        }
        internal void Wake() => _authority.Map.Wake();
    }
}
#endif
