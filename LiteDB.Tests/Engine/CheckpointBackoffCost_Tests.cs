using System.Diagnostics;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A waiting checkpoint attempt that leaves the WAL in place costs the committer its whole
    /// duration, and that duration grows with the WAL a long-lived reader keeps. The next
    /// waiting attempt therefore comes no sooner than nine times the cost of the last one.
    /// </summary>
    public class CheckpointBackoffCost_Tests
    {
        private long _now = Stopwatch.Frequency;

        private static long Ticks(int milliseconds) => milliseconds * Stopwatch.Frequency / 1000;

        private CheckpointBackoff Backoff() => new CheckpointBackoff { Timestamp = () => _now };

        [Fact]
        public void An_expensive_attempt_defers_the_next_one_by_nine_times_its_cost()
        {
            var backoff = this.Backoff();
            var started = backoff.Now();
            backoff.TryClaimWaitingAttempt().Should().BeTrue();
            _now += Ticks(100);
            backoff.Completed(started);

            _now += Ticks(899);
            backoff.TryClaimWaitingAttempt().Should().BeFalse("900 ms after a 100 ms attempt is the earliest next one");
            _now += Ticks(1);
            backoff.TryClaimWaitingAttempt().Should().BeTrue();
        }

        [Fact]
        public void A_cheap_attempt_keeps_the_ordinary_delay()
        {
            var backoff = this.Backoff();
            var started = backoff.Now();
            backoff.TryClaimWaitingAttempt().Should().BeTrue();
            _now += Ticks(1);
            backoff.Completed(started);

            _now += Ticks(48);
            backoff.TryClaimWaitingAttempt().Should().BeFalse("the initial delay of 50 ms is longer than nine times 1 ms");
            _now += Ticks(1);
            backoff.TryClaimWaitingAttempt().Should().BeTrue();
        }

        [Fact]
        public void A_truncation_clears_the_cost_too()
        {
            var backoff = this.Backoff();
            var started = backoff.Now();
            backoff.TryClaimWaitingAttempt().Should().BeTrue();
            _now += Ticks(500);
            backoff.Completed(started);
            backoff.Reset();
            backoff.TryClaimWaitingAttempt().Should().BeTrue("a reclaiming checkpoint ends every back-off");
        }
    }
}
