using System.Diagnostics;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A rationed waiting checkpoint attempt waits for the readers already admitted. Each attempt that
    /// is claimed after a failure waits longer, a fifth of its back-off delay from 10 to 100 ms, so a
    /// reader descheduled inside its lease cannot make every attempt fail.
    /// </summary>
    public class CheckpointBackoff_Tests
    {
        private long _now = Stopwatch.Frequency;

        private static long Ticks(int milliseconds) => milliseconds * Stopwatch.Frequency / 1000;

        [Fact]
        public void Each_failed_attempt_waits_longer_for_readers_up_to_a_fifth_of_its_delay()
        {
            var backoff = new CheckpointBackoff { Timestamp = () => _now };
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
    }
}
