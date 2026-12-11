#if NET8_0_OR_GREATER
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Review L-1: an idle participant can also be released from inside native admission, where
    /// a Direct open holds the process-wide Direct gate. That drain waits for no other process.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerGate_Tests : SharedLingerDutyFixture
    {
        [OneFileFact]
        public void Drain_under_the_direct_gate_never_sweeps_and_blocks_no_other_database()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var other = System.IO.Path.Combine(_directory, "other.db");
            using (var seed = new LiteDatabase(other)) seed.GetCollection("docs").Insert(Row(5, "other"));
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
            }
            table.Idle.Should().BeTrue();
            // Another process commits and stays: the drain is coordinated, not alone, and the WAL
            // has content, so a sweep would run and could wait for that process's bootstrap mutex.
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("write:2");
            using var atSweep = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedLogSweep.SweepStage = stage =>
            {
                if (stage != "detached") return;
                atSweep.Set();
                resume.Wait(TimeSpan.FromSeconds(20));
            };
            var gate = typeof(DirectProcessHost).GetField("Gate", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            // Exactly what NativeAdmission.Open does while DirectProcessHost.Attach holds its gate.
            var underGate = new Thread(() =>
            {
                lock (gate) SharedParticipantRegistry.ReleaseIdle(Filename, waitForClose: false, waitForIdleClose: false);
            });
            underGate.Start();
            try
            {
                SpinWait.SpinUntil(() => atSweep.IsSet || !underGate.IsAlive, TimeSpan.FromSeconds(20)).Should().BeTrue();
                var unrelated = Task.Run(() =>
                {
                    using var db = new LiteDatabase(other);
                    return Docs(db);
                });
                unrelated.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue(
                    "a drain under the process-wide Direct gate waits for no other process, so another database opens at once");
                unrelated.Result.Should().Equal("5=other");
                atSweep.IsSet.Should().BeFalse("the sweep can wait 2 s for another process's bootstrap mutex and never runs under that gate");
            }
            finally
            {
                resume.Set();
                underGate.Join();
                SharedLogSweep.SweepStage = null;
            }
            table.Closed.Should().BeTrue();
            // Nothing is stranded: the process that is still attached finishes the WAL when it leaves.
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }
    }
}
#endif
