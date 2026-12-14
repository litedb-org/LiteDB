using System;
using System.Diagnostics;

namespace LiteDB.Engine
{
    /// <summary>
    /// Rations the auto-checkpoint attempts that queue behind readers. Such an attempt stalls the
    /// committing thread and every new reader, so a long-lived reader must not make each commit pay for one.
    /// [ThreadSafe]
    /// </summary>
    internal sealed class CheckpointBackoff
    {
        private const int INITIAL_DELAY_MILLISECONDS = 50;
        private const int MAX_DELAY_MILLISECONDS = 1000;
        private const int MILLISECONDS_PER_SECOND = 1000;
        private const int MIN_WAIT_MILLISECONDS = 10;
        private const int MAX_WAIT_MILLISECONDS = 100;
        private const int WAIT_DIVISOR = 5;
        // A waiting attempt that changed nothing costs the committer its whole duration, which
        // grows with the WAL. Attempts then take at most one part in COST_FACTOR + 1 of its time.
        internal const int COST_FACTOR = 9;

        private static readonly long _initialDelay = ToTicks(INITIAL_DELAY_MILLISECONDS);
        private static readonly long _maxDelay = ToTicks(MAX_DELAY_MILLISECONDS);

        private readonly object _sync = new object();
        private long _delay;
        private long _retryAt;

#if TESTING
        internal Func<long> Timestamp { get; set; } = Stopwatch.GetTimestamp;

        internal int WaitingAttempts { get; private set; }
#else
        private static long Timestamp() => Stopwatch.GetTimestamp();
#endif

        /// <summary>
        /// Claim the next waiting attempt. The following one is scheduled up front, as if this one had
        /// failed, so concurrent committers cannot all wait at once; Reset() undoes it on success.
        /// </summary>
        public bool TryClaimWaitingAttempt() => this.TryClaimWaitingAttempt(out _);

        /// <summary>
        /// PROTOTYPE (f-issue2814-macos): the reader wait grows with the delay, one part in
        /// WAIT_DIVISOR of it, capped at MAX_WAIT_MILLISECONDS. A reader descheduled inside its lease
        /// outlasts a fixed 10 ms window on an oversubscribed host; a later attempt outwaits it.
        /// </summary>
        public bool TryClaimWaitingAttempt(out int waitMilliseconds)
        {
            waitMilliseconds = 0;
            lock (_sync)
            {
                var now = Timestamp();

                if (now < _retryAt) return false;

                _delay = _delay == 0 ? _initialDelay : Math.Min(_delay * 2, _maxDelay);
                _retryAt = now + _delay;
                waitMilliseconds = (int)Math.Min(MAX_WAIT_MILLISECONDS, Math.Max(MIN_WAIT_MILLISECONDS,
                    _delay * MILLISECONDS_PER_SECOND / Stopwatch.Frequency / WAIT_DIVISOR));
#if TESTING
                this.WaitingAttempts++;
#endif
                return true;
            }
        }

        /// <summary>The clock for <see cref="Completed"/>.</summary>
        public long Now() => Timestamp();

        /// <summary>
        /// A waiting attempt that began at <paramref name="started"/> ended without emptying the WAL:
        /// the next one comes no sooner than COST_FACTOR times its duration, whatever the delay says.
        /// </summary>
        public void Completed(long started)
        {
            lock (_sync)
            {
                var now = Timestamp();
                var cost = Math.Max(0, now - started);
                _retryAt = Math.Max(_retryAt, now + cost * COST_FACTOR);
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                _delay = 0;
                _retryAt = 0;
            }
        }

        private static long ToTicks(int milliseconds) => milliseconds * Stopwatch.Frequency / MILLISECONDS_PER_SECOND;
    }
}
