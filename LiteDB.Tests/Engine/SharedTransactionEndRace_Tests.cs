using System;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The owner thread's Rollback and another thread's release of the transaction's streamed
    /// result both try to end the same facade transaction. Every claim of a transaction that is
    /// still running is forced to meet a second one before either clears the state (a barrier at
    /// the "transaction-claim:running" stage), and the releasing thread is held after its
    /// reconcile, before it returns the result's own hold, while a victim begins on this facade.
    /// The hold must be returned once: a doubled release took a one-file pin to -1 holds, or under
    /// a new legacy transaction to 0, ending the tenure under it (its Commit was refused and a peer
    /// writer wedged). On the lease-file path the foreign end leaked the owner's mutex recursion.
    /// </summary>
    [Collection(nameof(SharedAbandonedReaderCollection))]
    public class SharedTransactionEndRace_Tests
    {
        private static readonly TimeSpan Meet = TimeSpan.FromSeconds(2);

#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Racing_ends_of_one_one_file_transaction_return_its_hold_once(bool victim) =>
            this.Racing_ends_of_one_transaction_return_its_hold_once(oneFile: true, victim);
#endif

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        public void Racing_ends_of_one_transaction_return_its_hold_once(bool oneFile, bool victim)
        {
            using var file = new TempFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            var settings = new EngineSettings { Filename = file.Filename, SharedOneFile = oneFile };
            var engine = new SharedEngine(settings);
            SharedEngine peer = null;
            using var barrier = new Barrier(2);
            using var release = new ManualResetEventSlim();
            using var held = new ManualResetEventSlim();
            Thread other = null;
            Exception otherError = null;
            var met = 0;
            try
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                var reader = engine.Query("docs", new Query());
                reader.Should().BeOfType<SharedDataReader>("the result must stream beyond the buffering budget");
                reader.Read().Should().BeTrue();

                engine.OwnershipStage = stage =>
                {
                    if (stage == "transaction-claim:running")
                    {
                        // A second claim of the same running transaction would meet this one here.
                        if (barrier.SignalAndWait(Meet)) Interlocked.Increment(ref met);
                    }
                    else if (stage == "result-reconciled" && ReferenceEquals(Thread.CurrentThread, other))
                    {
                        held.Set();
                        release.Wait(TimeSpan.FromSeconds(30));
                    }
                };
                var fired = 0;
                Monitor(engine).AfterTransactionExit = () =>
                {
                    if (Interlocked.Exchange(ref fired, 1) != 0) return;
                    other = new Thread(() => otherError = Record.Exception(() => reader.Dispose())) { IsBackground = true };
                    other.Start();
                    // Let the releasing thread reach its reconcile inside this window.
                    Thread.Sleep(200);
                };

                engine.Rollback().Should().BeTrue();
                fired.Should().Be(1);
                held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the releasing thread must have passed its reconcile");
                met.Should().Be(0, "two ends of one running transaction must never both claim it");
                AssertReturned(engine, oneFile, outstanding: 1, "only the result's own hold is still owed");

                if (victim)
                {
                    // A new transaction of the owner begins while the stale release is still owed.
                    engine.BeginTrans().Should().BeTrue();
                    engine.Insert("victim", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                }
                release.Set();
                other.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                otherError.Should().BeNull();
                engine.OwnershipStage = null;

                peer = new SharedEngine(settings.Clone());
                Exception peerError = null;
                var write = new Thread(() => peerError = Record.Exception(() =>
                    peer.Insert("peer", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32))) { IsBackground = true };
                write.Start();
                if (victim)
                {
                    write.Join(Meet).Should().BeFalse("writer ownership stays with the open victim transaction");
                    engine.Commit().Should().BeTrue("the victim keeps its ownership and completes on its thread");
                }
                write.Join(TimeSpan.FromSeconds(10)).Should().BeTrue("no ownership remains after the last transaction");
                peerError.Should().BeNull();
                AssertReturned(engine, oneFile, outstanding: 0, "every hold was returned exactly once");
            }
            finally
            {
                engine.OwnershipStage = null;
                release.Set();
                other?.Join(TimeSpan.FromSeconds(10));
                peer?.Dispose();
                engine.Dispose();
            }

            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("docs").Count().Should().Be(160);
            db.GetCollection("other").Count().Should().Be(0);
            db.GetCollection("victim").Count().Should().Be(victim ? 1 : 0);
            db.GetCollection("peer").Count().Should().Be(1);
        }

        private static readonly BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static TransactionMonitor Monitor(SharedEngine engine)
        {
            var core = (LiteEngine)typeof(SharedEngine).GetField("_engine", Any).GetValue(engine);
            return (TransactionMonitor)typeof(LiteEngine).GetField("_monitor", Any).GetValue(core);
        }

        /// <summary>The owner holds no transaction ownership; only <paramref name="outstanding"/> result holds remain.</summary>
        private static void AssertReturned(SharedEngine engine, bool oneFile, int outstanding, string because)
        {
            var pin = engine.Pin;
            if (pin != null)
            {
                var holds = (int)typeof(SharedMutexPin).GetField("_holds", Any).GetValue(pin);
                var running = (bool)typeof(SharedEngine).GetField("_transactionRunning", Any).GetValue(engine);
                holds.Should().Be(outstanding + (running ? 1 : 0), because);
            }
            else if (!oneFile && outstanding == 0)
                engine.MutexOwner.IsHeld.Should().BeFalse(because);
        }
    }
}
