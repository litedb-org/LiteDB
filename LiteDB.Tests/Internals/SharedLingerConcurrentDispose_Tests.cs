#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Review of #3174, M3: the last writable Dispose of a process completes the data file. Connections that are
    /// disposed at the same time saw each other and all left that to the others. With a read-only process attached
    /// nothing completed the file later either.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerConcurrentDispose_Tests : SharedLingerDutyFixture
    {
        [OneFileTheory]
        [InlineData(2, false)]
        [InlineData(2, true)]
        [InlineData(4, false)]
        [InlineData(4, true)]
        public void Connections_disposed_at_the_same_time_complete_the_data_file(int count, bool readOnlyPeer)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(0));
            if (readOnlyPeer)
            {
                var peer = StartPeer(Lingering);
                peer.Do("open:ro");
                peer.Do("read");
            }
            var databases = Enumerable.Range(1, count).Select(_ => new LiteDatabase(Connection(Lingering))).ToArray();
            for (var id = 1; id <= count; id++) databases[id - 1].GetCollection("docs").Insert(Row(id));

            // Every Dispose has decided whether it is the last before any of them leaves.
            var decided = new Barrier(count);
            using var step = new ThreadLocal<bool>();
            var due = 0;
            SharedEngine.IdleCheckpointStage = stage =>
            {
                if (step.Value) return;
                step.Value = true;
                if (stage != "skip:not-due") Interlocked.Increment(ref due);
                decided.SignalAndWait(TimeSpan.FromSeconds(20)).Should().BeTrue();
            };
            var failures = new Exception[count];
            var threads = Enumerable.Range(0, count).Select(index => new Thread(() =>
            {
                try { databases[index].Dispose(); }
                catch (Exception error) { failures[index] = error; }
            }) { IsBackground = true }).ToArray();
            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join(TimeSpan.FromSeconds(60)).Should().BeTrue();
            SharedEngine.IdleCheckpointStage = null;

            failures.Should().OnlyContain(error => error == null);
            due.Should().Be(1, "exactly one of them is the last writable connection to leave");
            this.DataFileAlone().Should().Equal(Enumerable.Range(0, count + 1).Select(id => id + "=saved"),
                "after the last writable Dispose the data file alone is the whole database");
        }

        // A connection that stays is not leaving: the one that is disposed next to it does not run the step, and the
        // one that stays runs it later, also when it was parked and adopted in between.
        [OneFileFact]
        public void A_connection_that_was_parked_and_adopted_counts_as_in_use_again()
        {
            for (var round = 1; round <= 3; round++)
            {
                var first = new LiteDatabase(Connection(Lingering)); // adopts the parked connection from round 2 on
                var second = new LiteDatabase(Connection(Lingering));
                first.GetCollection("docs").Insert(Row(10 * round));
                second.GetCollection("docs").Insert(Row(10 * round + 1));
                IdleStages(first.Dispose).Should().Equal("skip:not-due");
                IdleStages(second.Dispose).Should().NotContain("skip:not-due");
                this.DataFileAlone().Should().HaveCount(2 * round);
            }
        }
    }
}
#endif
