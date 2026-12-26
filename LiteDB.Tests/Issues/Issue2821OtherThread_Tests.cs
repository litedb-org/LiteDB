#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Internals;
using Xunit;
using static LiteDB.Tests.Issues.Issue2821SavedCommit_Tests;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// The checkpoint after a commit waits for another thread's transaction, and that thread's failure stops the
    /// engine. The checkpoint itself only finds a lock that is gone, which says nothing about the commit: the
    /// other failure decides.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class Issue2821OtherThread_Tests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Theory]
        [InlineData("read", true)]
        // What was synced before may be unreadable too.
        [InlineData("damage", false)]
        // The system drops what it had not stored: only a synced commit is safe.
        [InlineData("read-only", true)]
        [InlineData("read-only", false)]
        public async Task Failure_that_ends_the_wait_of_the_checkpoint_decides(string found, bool saved)
        {
            using var file = new SeededFile(null);
            file.Seed();
            using var events = new CheckpointEvents(file.Filename);
            using (var engine = new LiteEngine(file.Settings(durable: found != "read-only" || saved)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var reading = new ManualResetEventSlim())
            using (var waiting = new ManualResetEventSlim())
            {
                Thread other = null;
                Exception failure = found == "damage"
                    ? new LiteException(LiteException.CHECKSUM_MISMATCH, "injected damage")
                    : new IOException("injected failure", found == "read-only" ? Issue2821FailedSync_Tests.ReadOnlyCode : 0);
                engine.SimulateDiskReadFail = page =>
                {
                    if (Thread.CurrentThread != other) return;
                    reading.Set();
                    waiting.Wait(Bound).Should().BeTrue();
                    throw failure;
                };
                var update = GroupCommitBarrierGate.Run(() =>
                {
                    other = Thread.CurrentThread;
                    db.GetCollection("rows").Update(Row(0));
                });
                reading.Wait(Bound).Should().BeTrue("the other thread reads in its transaction");
                Gate(engine).ExclusiveWaitBegun = waiting.Set;
                ((EngineState)Private(engine, "_state")).CheckpointReaderWait = (int)Bound.TotalMilliseconds;

                var commit = Record.Exception(() => db.GetCollection("more").Insert(Row(1)));

                waiting.IsSet.Should().BeTrue("the checkpoint waited");
                (await Task.WhenAny(update, Task.Delay(Bound))).Should().BeSameAs(update);
                (await update).Should().NotBeNull();
                if (!saved)
                {
                    if (found == "damage") commit.Should().BeSameAs(failure, "damage is never hidden");
                    else commit.Should().BeOfType<IOException>().Which.InnerException.Should().BeSameAs(failure);
                    events.Messages.Should().BeEmpty("the caller has the failure");
                }
                else
                {
                    commit.Should().BeNull();
                    events.Messages.Should().Equal(new[] { failure.Message }, "it names the cause, not the lock that is gone");
                }
            }
            using var reopened = file.Open(ConnectionType.Direct);
            reopened.GetCollection("more").Exists("_id = 1").Should().BeTrue();
        }

        private static TransactionGate Gate(LiteEngine engine)
        {
            var locker = Private(engine, "_locker");
            return (TransactionGate)Private(locker, "_transaction");
        }

        private static object Private(object owner, string field) =>
            owner.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(owner);
    }
}
#endif
