using System;
using System.Diagnostics;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    public class TransactionGateTimeout_Tests
    {
        /// <summary>
        /// A waiter that is woken without being admitted waits for the rest of its timeout. Only a lower
        /// bound: a slow machine can only make it longer.
        /// </summary>
        [Fact]
        public void A_blocked_waiter_that_is_woken_early_waits_out_its_timeout()
        {
            var timeout = TimeSpan.FromSeconds(1);
            using var gate = new TransactionGate();
            var reader = new object();
            gate.TryEnterReadLock(TimeSpan.Zero, reader).Should().BeTrue();

            var entered = true;
            var waited = TimeSpan.Zero;
            var writer = new Thread(() =>
            {
                var watch = Stopwatch.StartNew();
                entered = gate.TryEnterWriteLock(timeout);
                waited = watch.Elapsed;
            });
            writer.Start();
            // A nested read of the same owner is admitted, and its end wakes the writer.
            while (!writer.Join(5))
            {
                gate.TryEnterReadLock(TimeSpan.Zero, reader).Should().BeTrue();
                gate.ExitReadLock(reader);
            }

            entered.Should().BeFalse();
            // The stopwatch can have another resolution than the wait itself.
            waited.Should().BeGreaterThanOrEqualTo(timeout - TimeSpan.FromMilliseconds(20));
            gate.ExitReadLock(reader);
            gate.TryEnterWriteLock(TimeSpan.Zero).Should().BeTrue();
            gate.ExitWriteLock();
        }
    }
}
