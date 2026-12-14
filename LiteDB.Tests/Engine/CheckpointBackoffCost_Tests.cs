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

        [Fact]
        public void Each_failed_attempt_waits_longer_for_readers_up_to_a_fifth_of_its_delay()
        {
            var backoff = this.Backoff();
            var waits = new int[8];
            for (var i = 0; i < waits.Length; i++)
            {
                waits[i] = backoff.ClaimWaitingAttempt();
                backoff.ClaimWaitingAttempt().Should().Be(0, "the next attempt is not due yet");
                _now += Ticks(1000);
            }
            // Delays 50, 100, 200, 400, 800 and then 1000 ms: a fifth of each, 10 to 100 ms.
            waits.Should().Equal(10, 20, 40, 80, 100, 100, 100, 100);

            backoff.Reset();
            backoff.ClaimWaitingAttempt().Should().Be(10, "a reclaiming checkpoint restarts the ladder");
        }

        [Theory]
        [InlineData(1, 1, 10)]
        [InlineData(0, 1, 10)]
        [InlineData(5, 0, 10)]
        [InlineData(2, 1, 16)]
        [InlineData(3, 1, 36)]
        [InlineData(4, 1, 64)]
        [InlineData(7, 1, 196)]
        [InlineData(8, 1, 250)]
        [InlineData(1000, 1, 250)]
        public void The_drain_deadline_grows_with_the_WAL_and_is_capped(int walThresholds, int threshold, int expected)
        {
            const long unit = 8192L * 1000;
            WalIndexService.DrainMilliseconds(walThresholds * unit, threshold * unit).Should().Be(expected);
            WalIndexService.DrainMilliseconds(walThresholds * unit + unit - 1, threshold * unit).Should().Be(expected,
                "the deadline steps at whole multiples of the threshold");
        }
    }
}
