using System;
using System.Diagnostics;
using LiteDB.Utils;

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
        // A waiting attempt outwaits the readers already admitted for one part in WAIT_DIVISOR of its
        // delay, within these bounds. A fixed 10 ms window can fail every time on an oversubscribed
        // host: a short reader descheduled inside its lease stays there for a whole time slice.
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

        public bool TryClaimWaitingAttempt() => this.ClaimWaitingAttempt() != 0;

        /// <summary>
        /// Claim the next waiting attempt: how long it may wait for admitted readers, or 0 when it is
        /// not due. The following one is scheduled up front, as if this one had failed, so concurrent
        /// committers cannot all wait at once; Reset() undoes it on success. The wait grows with the
        /// delay, so attempts that keep failing wait longer, yet never longer than a fifth of the delay.
        /// </summary>
        public int ClaimWaitingAttempt()
        {
            using (UninterruptedLock.Enter(_sync))
            {
                var now = Timestamp();

                if (now < _retryAt) return 0;

                _delay = _delay == 0 ? _initialDelay : Math.Min(_delay * 2, _maxDelay);
                _retryAt = now + _delay;
#if TESTING
                this.WaitingAttempts++;
#endif
                var wait = _delay * MILLISECONDS_PER_SECOND / Stopwatch.Frequency / WAIT_DIVISOR;
                return (int)Math.Min(MAX_WAIT_MILLISECONDS, Math.Max(MIN_WAIT_MILLISECONDS, wait));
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
            using (UninterruptedLock.Enter(_sync))
            {
                var now = Timestamp();
                var cost = Math.Max(0, now - started);
                _retryAt = Math.Max(_retryAt, now + cost * COST_FACTOR);
            }
        }

        public void Reset()
        {
            using (UninterruptedLock.Enter(_sync))
            {
                _delay = 0;
                _retryAt = 0;
            }
        }

        private static long ToTicks(int milliseconds) => milliseconds * Stopwatch.Frequency / MILLISECONDS_PER_SECOND;
    }
}
