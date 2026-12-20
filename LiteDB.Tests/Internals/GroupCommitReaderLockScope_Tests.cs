#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// AS2-PERF-04: a writer that starts its write snapshot while another writer's
    /// safepoint batch owns the WAL stream must not keep the WAL-index lock while it
    /// waits, or unrelated readers stall behind the whole batch.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitReaderLockScope_Tests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task Reader_finishes_while_a_writer_waits_behind_a_paused_safepoint_batch()
        {
            using var file = new TempFile();
            var settings = new EngineSettings { Filename = file.Filename, DurableCommits = true, TransactionPageLimit = 8 };
            var big = new string('a', 120_000);
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var disk = (DiskService)typeof(LiteEngine).GetField("_disk", flags).GetValue(engine);
                var walIndex = (WalIndexService)typeof(LiteEngine).GetField("_walIndex", flags).GetValue(engine);
                disk.CommitGroup.Should().NotBeNull("the scenario needs an eligible commit group");
                db.GetCollection("a").Insert(new BsonDocument { ["_id"] = 1 });
                db.GetCollection("b").Insert(new BsonDocument { ["_id"] = 1 });
                db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1, ["v"] = "checkpointed" });
                db.Checkpoint();
                // C then resolves a nonzero-version page through the WAL index.
                db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 2, ["v"] = "wal" });

                using var paused = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                using var captured = new ManualResetEventSlim();
                int aThread = -1, bThread = -1, batches = 0;
                EngineState.SimulateProcessCrash = phase =>
                {
                    if (phase != "wal-before-batch-flush" || Environment.CurrentManagedThreadId != Volatile.Read(ref aThread)) return;
                    if (Interlocked.Increment(ref batches) != 1) return;
                    paused.Set();
                    release.Wait(TimeSpan.FromSeconds(60));
                };
                walIndex.SnapshotCaptured = () =>
                {
                    if (Environment.CurrentManagedThreadId == Volatile.Read(ref bThread)) captured.Set();
                };
                Task a = null, b = null;
                try
                {
                    // A holds the WAL stream monitor in its first safepoint batch.
                    a = Task.Factory.StartNew(() =>
                    {
                        Volatile.Write(ref aThread, Environment.CurrentManagedThreadId);
                        db.GetCollection("a").Insert(new BsonDocument { ["_id"] = 2, ["payload"] = big });
                    }, TaskCreationOptions.LongRunning);
                    paused.Wait(Wait).Should().BeTrue("A must pause inside a safepoint batch");

                    b = Task.Factory.StartNew(() =>
                    {
                        Volatile.Write(ref bThread, Environment.CurrentManagedThreadId);
                        db.GetCollection("b").Insert(new BsonDocument { ["_id"] = 2, ["v"] = "b" });
                    }, TaskCreationOptions.LongRunning);
                    captured.Wait(Wait).Should().BeTrue(
                        "B's write snapshot must capture its dependency without waiting for A's WAL stream");

                    var c = Task.Factory.StartNew(() => db.GetCollection("c").FindAll()
                        .Select(x => x["v"].AsString).ToArray(), TaskCreationOptions.LongRunning);
                    (await Task.WhenAny(c, Task.Delay(Wait))).Should().BeSameAs(c, "reader C must finish while A is paused");
                    (await c).Should().Equal("checkpointed", "wal");
                    paused.IsSet.Should().BeTrue();
                    a.IsCompleted.Should().BeFalse("A is still paused in its batch");
                    b.IsCompleted.Should().BeFalse("B's commit still appends behind A's batch");
                }
                finally
                {
                    release.Set();
                    if (a != null) await a.WaitAsync(Wait);
                    if (b != null) await b.WaitAsync(Wait);
                    EngineState.SimulateProcessCrash = null;
                    walIndex.SnapshotCaptured = null;
                }

                Verify(db, big);
            }

            using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename });
            Verify(reopened, big);
        }

        private static void Verify(LiteDatabase db, string big)
        {
            db.GetCollection("a").FindById(2)["payload"].AsString.Should().Be(big);
            db.GetCollection("b").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2);
            db.GetCollection("c").FindAll().Select(x => x["v"].AsString).Should().Equal("checkpointed", "wal");
        }
    }
}
#endif
