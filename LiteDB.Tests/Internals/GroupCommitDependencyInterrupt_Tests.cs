#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Internals
{
    // AS2-INPROC-02: a statement failure must settle its automatic transaction even when the
    // wait for a pending predecessor's group commit is interrupted. Otherwise the next write
    // on that thread reuses the stale transaction (isNew=false) and is acknowledged without
    // ever being committed.
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitDependencyInterrupt_Tests
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Fact]
        public void Interrupted_dependency_wait_does_not_leave_a_reusable_auto_transaction()
        {
            using var file = new TempFile();
            var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using (var db = new LiteDatabase(engine))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 0 });
                using var held = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                using var waiting = new ManualResetEventSlim();
                using var caught = new ManualResetEventSlim();
                using var retry = new ManualResetEventSlim();
                engine.SimulateCrashPoint = point =>
                {
                    if (point == "wal-before-durable-flush" && !held.IsSet)
                    {
                        held.Set();
                        release.Wait(Bound).Should().BeTrue();
                    }
                    if (point == "wal-before-ticket-completion" && held.IsSet) waiting.Set();
                };
                Exception leaderFailure = null, waiterFailure = null, firstError = null;
                var activeAfterError = true;
                var retried = false;
                var leader = new Thread(() =>
                {
                    try { rows.Insert(new BsonDocument { ["_id"] = 1 }); }
                    catch (Exception error) { leaderFailure = error; }
                }) { IsBackground = true };
                leader.Start();
                held.Wait(Bound).Should().BeTrue();

                var waiter = new Thread(() =>
                {
                    try
                    {
                        try { rows.Insert(new BsonDocument { ["_id"] = 1 }); }
                        catch (Exception error)
                        {
                            firstError = error;
                            activeAfterError = engine.GetMonitor().GetThreadTransaction() != null;
                            caught.Set();
                            retry.Wait(Bound).Should().BeTrue();
                        }
                        rows.Insert(new BsonDocument { ["_id"] = 2 });
                        retried = true;
                    }
                    catch (Exception error) { waiterFailure = error; }
                }) { IsBackground = true };
                waiter.Start();
                waiting.Wait(Bound).Should().BeTrue("the duplicate must wait for the predecessor's durability");
                SpinWait.SpinUntil(() => waiter.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Bound).Should().BeTrue();
                waiter.Interrupt();
                caught.Wait(Bound).Should().BeTrue();

                release.Set();
                leader.Join(Bound).Should().BeTrue();
                retry.Set();
                waiter.Join(Bound).Should().BeTrue();
                engine.SimulateCrashPoint = null;

                leaderFailure.Should().BeNull();
                firstError.Should().BeOfType<ThreadInterruptedException>();
                activeAfterError.Should().BeFalse("no exit may leave the statement's automatic transaction registered");
                waiterFailure.Should().BeNull();
                retried.Should().BeTrue();
            }

            using var cold = new LiteDatabase(file.Filename);
            cold.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 0, 1, 2 },
                "an acknowledged insert must be committed");
        }
    }
}
#endif
