#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;
using static LiteDB.Tests.Issues.Issue2821SavedCommit_Tests;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// A checkpoint syncs the log beside the sync of a commit group: what its success proves for the commits
    /// that still wait, and what it does not prove (#2821).
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitCoveredSync_Tests
    {
        private const int EIO = 5;
        private const int EINVAL = 22;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        /// <summary>
        /// The second commit joins the log while the first one's sync runs. The checkpoint's sync covers it, and
        /// the first one's succeeds too, so the second is saved, whatever fails after that: its own sync, or the
        /// checkpoint in the data file or in its next sync of the log, which stops the engine before that sync.
        /// </summary>
        [Theory]
        [InlineData("own-sync")]
        [InlineData("own-sync-beside-a-Dispose")]
        [InlineData("data-write")]
        [InlineData("second-log-sync")]
        public async Task Commit_behind_a_running_sync_is_saved_by_the_checkpoints_sync(string failure)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var appended = new ManualResetEventSlim())
            {
                var ownSync = failure.StartsWith("own-sync");
                db.CheckpointSize = 0;
                db.GetCollection("first").Insert(Row(0));
                db.GetCollection("second").Insert(Row(0));
                Thread leader = null, follower = null;
                Task<Exception> closing = null;
                int covered = 0, own = 0;
                NativeFileSync.SimulateErrno = path =>
                {
                    if (path != log) return 0;
                    if (Thread.CurrentThread == leader)
                    {
                        held.Set();
                        release.Wait(Bound).Should().BeTrue();
                        return 0;
                    }
                    if (Thread.CurrentThread != follower)
                    {
                        // It waits for the first commit's sync, which needs the log that the checkpoint holds to end its commit.
                        release.Set();
                        return ++covered == 2 && failure == "second-log-sync" ? EIO : 0;
                    }
                    own++;
                    if (failure == "own-sync-beside-a-Dispose")
                    {
                        closing = GroupCommitBarrierGate.Run(engine.Dispose);
                        SpinWait.SpinUntil(() => State(engine).Disposed, Bound).Should().BeTrue();
                    }
                    return EIO;
                };
                engine.SimulateCrashPoint = point =>
                {
                    if (point == "wal-before-ticket-completion" && Thread.CurrentThread == follower) appended.Set();
                };
                if (failure == "data-write") engine.SimulateDataWriteFail = page => throw new IOException("data full");
                try
                {
                    var first = GroupCommitBarrierGate.Run(() =>
                    {
                        leader = Thread.CurrentThread;
                        db.GetCollection("first").Insert(Row(1));
                    });
                    held.Wait(Bound).Should().BeTrue();
                    var second = GroupCommitBarrierGate.Run(() =>
                    {
                        follower = Thread.CurrentThread;
                        db.GetCollection("second").Insert(Row(1));
                    });
                    appended.Wait(Bound).Should().BeTrue();
                    var checkpoint = GroupCommitBarrierGate.Run(() => engine.Checkpoint());
                    if (!ownSync) SpinWait.SpinUntil(() => engine.StorageUncertain, Bound).Should().BeTrue();
                    else (await Ends(checkpoint)).Should().BeNull();
                    covered.Should().BeGreaterThan(0);
                    release.Set();
                    (await Ends(first)).Should().BeNull();
                    (await Ends(second)).Should().BeNull("a sync covered it, and no sync beside that one failed");
                    if (!ownSync) (await Ends(checkpoint)).Should().BeAssignableTo<IOException>();
                    own.Should().Be(ownSync ? 1 : 0);
                    if (closing != null) (await Ends(closing)).Should().BeNull();
                }
                finally
                {
                    release.Set();
                    NativeFileSync.SimulateErrno = null;
                }
            }
            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("first").Count().Should().Be(2);
            reopened.GetCollection("second").Count().Should().Be(2);
        }

        /// <summary>
        /// A commit waits for the log, which another commit's checkpoint holds and has synced with it. Then a Dispose
        /// begins: the waiting commit does no sync of its own any more, but it needs none.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Commit_that_waits_behind_a_checkpoint_is_saved_by_its_sync(bool dispose)
        {
            using var file = new SeededFile(null);
            int own = 0, covered = 0;
            using (var engine = new LiteEngine(file.Settings(durable: true)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var open = new ManualResetEventSlim())
            using (var commit = new ManualResetEventSlim())
            using (var appended = new ManualResetEventSlim())
            using (var synced = new ManualResetEventSlim())
            using (var finish = new ManualResetEventSlim())
            {
                db.CheckpointSize = 0;
                db.GetCollection("first").Insert(Row(0));
                db.GetCollection("second").Insert(Row(0));
                db.CheckpointSize = 1;
                Thread waiter = null;
                Task<Exception> closing = null;
                var second = GroupCommitBarrierGate.Run(() =>
                {
                    waiter = Thread.CurrentThread;
                    db.BeginTrans().Should().BeTrue();
                    db.GetCollection("second").Insert(Row(1));
                    open.Set();
                    commit.Wait(Bound).Should().BeTrue();
                    db.Commit().Should().BeTrue();
                });
                open.Wait(Bound).Should().BeTrue();
                engine.SimulateCrashPoint = point =>
                {
                    if (point == "wal-before-ticket-completion" && Thread.CurrentThread == waiter)
                    {
                        appended.Set();
                        synced.Wait(Bound).Should().BeTrue();
                    }
                    if (point == "checkpoint-before-page-write" && Thread.CurrentThread != waiter && !synced.IsSet)
                    {
                        synced.Set();
                        finish.Wait(Bound).Should().BeTrue();
                    }
                };
                engine.CheckpointStage = stage =>
                {
                    if (stage != "before-commit-lock" || commit.IsSet) return;
                    commit.Set();
                    appended.Wait(Bound).Should().BeTrue();
                };
                using (new SyncErrno(path =>
                {
                    if (path != file.Log) return 0;
                    if (Thread.CurrentThread == waiter) own++;
                    else covered++;
                    return 0;
                }))
                {
                    try
                    {
                        var first = GroupCommitBarrierGate.Run(() => db.GetCollection("first").Insert(Row(1)));
                        synced.Wait(Bound).Should().BeTrue();
                        covered.Should().BeGreaterThan(1, "the first commit's own sync, and the checkpoint's");
                        // It is the group's leader now, and waits for the log.
                        var group = typeof(WalCommitGroup).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)
                            .GetValue(typeof(DiskService).GetField("_commitGroup", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Disk(engine)));
                        SpinWait.SpinUntil(() => !Free(group) && (waiter.ThreadState & ThreadState.WaitSleepJoin) != 0, Bound).Should().BeTrue();
                        if (dispose)
                        {
                            closing = GroupCommitBarrierGate.Run(engine.Dispose);
                            SpinWait.SpinUntil(() => State(engine).Disposed, Bound).Should().BeTrue();
                        }
                        finish.Set();
                        (await Ends(first)).Should().BeNull();
                        (await Ends(second)).Should().BeNull("the checkpoint synced it");
                        if (closing != null) (await Ends(closing)).Should().BeNull();
                        (own > 0).Should().Be(!dispose);
                    }
                    finally
                    {
                        commit.Set();
                        synced.Set();
                        finish.Set();
                    }
                }
            }
            using var reopened = file.Open(ConnectionType.Direct);
            reopened.GetCollection("second").Count().Should().Be(2);

            static bool Free(object gate)
            {
                if (!Monitor.TryEnter(gate)) return false;
                Monitor.Exit(gate);
                return true;
            }
        }

        /// <summary>
        /// The storage refuses the commit's sync and then fails the checkpoint's: nothing ever synced the commit,
        /// so the checkpoint writes it again.
        /// </summary>
        [Fact]
        public void Refused_sync_of_a_commit_confirms_nothing()
        {
            using var file = new SeededFile(null);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(0));
            var disk = Disk(engine);
            var end = disk.GetFileLength(FileOrigin.Log);
            var rewritten = long.MaxValue;
            disk.LogRewritten = (position, all) => { if (all) rewritten = Math.Min(rewritten, position); };
            var answer = EINVAL;
            using (new SyncErrno(path => path == file.Log ? answer : 0))
            {
                db.GetCollection("rows").Insert(Row(1));
                answer = EIO;
                Action checkpoint = () => engine.Checkpoint();
                checkpoint.Should().Throw<IOException>();
            }
            rewritten.Should().Be(end);
        }

        /// <summary>
        /// The storage refuses every sync of the checkpoint, which then fails in the data file. No sync covered the
        /// waiting commit, so it is not reported as saved. Control: the checkpoint's syncs succeed.
        /// </summary>
        [Theory]
        [InlineData(EINVAL)]
        [InlineData(0)]
        public async Task Refused_sync_of_the_checkpoint_covers_no_waiting_commit(int answer)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(0));
            Thread waiter = null;
            engine.SimulateCrashPoint = point =>
            {
                if (point != "wal-before-ticket-completion" || Thread.CurrentThread != waiter) return;
                held.Set();
                release.Wait(Bound).Should().BeTrue();
            };
            engine.SimulateDataWriteFail = page => throw new IOException("data full");
            using var sync = new SyncErrno(path => path == log ? answer : 0);
            try
            {
                var waiting = GroupCommitBarrierGate.Run(() =>
                {
                    waiter = Thread.CurrentThread;
                    db.GetCollection("rows").Insert(Row(1));
                });
                held.Wait(Bound).Should().BeTrue();
                (await Ends(GroupCommitBarrierGate.Run(() => engine.Checkpoint()))).Should().BeAssignableTo<IOException>();
                release.Set();
                var commit = await Ends(waiting);
                if (answer == 0) commit.Should().BeNull();
                else commit.Should().BeAssignableTo<IOException>();
            }
            finally { release.Set(); }
        }

        /// <summary>
        /// Two commits; the storage refuses the sync of the second, and then the sync of the first one's checkpoint
        /// fails. Only the commit whose own sync succeeded is known to be saved.
        /// </summary>
        [Fact]
        public async Task Refused_sync_of_another_commit_puts_only_that_one_in_doubt()
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var open = new ManualResetEventSlim())
            using (var commit = new ManualResetEventSlim())
            using (var refused = new ManualResetEventSlim())
            {
                db.CheckpointSize = 0;
                db.GetCollection("first").Insert(Row(0));
                db.GetCollection("second").Insert(Row(0));
                db.CheckpointSize = 1;
                Thread other = null;
                var second = GroupCommitBarrierGate.Run(() =>
                {
                    other = Thread.CurrentThread;
                    db.BeginTrans().Should().BeTrue();
                    db.GetCollection("second").Insert(Row(1));
                    open.Set();
                    commit.Wait(Bound).Should().BeTrue();
                    db.Commit().Should().BeTrue();
                });
                open.Wait(Bound).Should().BeTrue();
                TransactionService.AfterCommitStateSet = transaction =>
                {
                    // The second commit ends: hold it before its own checkpoint until the first one's failed.
                    if (Thread.CurrentThread != other) return;
                    refused.Set();
                    SpinWait.SpinUntil(() => State(engine).Stopped, Bound).Should().BeTrue();
                };
                engine.CheckpointStage = stage =>
                {
                    if (stage != "before-commit-lock" || commit.IsSet) return;
                    commit.Set();
                    refused.Wait(Bound).Should().BeTrue();
                };
                using (new SyncErrno(path => path != log || !commit.IsSet ? 0 : Thread.CurrentThread == other ? EINVAL : EIO))
                {
                    try
                    {
                        (await Ends(GroupCommitBarrierGate.Run(() => db.GetCollection("first").Insert(Row(1)))))
                            .Should().BeNull("its own sync succeeded");
                        (await Ends(second)).Should().BeAssignableTo<IOException>("no sync covered it before one failed");
                    }
                    finally
                    {
                        commit.Set();
                        TransactionService.AfterCommitStateSet = null;
                    }
                }
            }
            using var reopened = new LiteDatabase(file.Filename);
            reopened.GetCollection("first").Count().Should().Be(2);
        }

        /// <summary>A commit that asks for its sync only after the storage refused a later one is still known to be synced.</summary>
        [Fact]
        public void Commit_group_tells_the_refused_commits_from_the_synced_ones()
        {
            using var file = new SeededFile(null);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(0));
            var disk = Disk(engine);
            long Ticket()
            {
                var pages = new TransactionPages();
                disk.CaptureCommitDependency(pages);
                return pages.CommitTicket;
            }
            db.GetCollection("rows").Insert(Row(1));
            var synced = Ticket();
            using (new SyncErrno(path => path == file.Log ? EINVAL : 0)) db.GetCollection("rows").Insert(Row(2));
            var refused = Ticket();
            refused.Should().Be(synced + 1);
            disk.CompleteCommitTicket(synced).Should().Be(0);
            disk.MayBeLost(disk.CompleteCommitTicket(refused)).Should().BeTrue();
            engine.Checkpoint();
            disk.MayBeLost(disk.CompleteCommitTicket(refused)).Should().BeFalse("the checkpoint could sync the log");
        }

        /// <summary>The storage refuses the syncs of two groups: the first commit stays without a sync when the second ends.</summary>
        [Fact]
        public async Task Commit_group_remembers_the_first_refused_commit()
        {
            using var file = new SeededFile(null);
            using var engine = new LiteEngine(file.Settings(durable: true));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var appended = new ManualResetEventSlim();
            db.CheckpointSize = 0;
            db.GetCollection("first").Insert(Row(0));
            db.GetCollection("second").Insert(Row(0));
            var disk = Disk(engine);
            Thread leader = null, follower = null;
            engine.SimulateCrashPoint = point =>
            {
                if (point == "wal-before-ticket-completion" && Thread.CurrentThread == follower) appended.Set();
            };
            using var sync = new SyncErrno(path =>
            {
                if (path != file.Log) return 0;
                if (Thread.CurrentThread == leader)
                {
                    held.Set();
                    release.Wait(Bound).Should().BeTrue();
                }
                return EINVAL;
            });
            try
            {
                var first = GroupCommitBarrierGate.Run(() =>
                {
                    leader = Thread.CurrentThread;
                    db.GetCollection("first").Insert(Row(1));
                });
                held.Wait(Bound).Should().BeTrue();
                var second = GroupCommitBarrierGate.Run(() =>
                {
                    follower = Thread.CurrentThread;
                    db.GetCollection("second").Insert(Row(1));
                });
                appended.Wait(Bound).Should().BeTrue();
                release.Set();
                (await Ends(first)).Should().BeNull();
                (await Ends(second)).Should().BeNull();
            }
            finally { release.Set(); }
            var pages = new TransactionPages();
            disk.CaptureCommitDependency(pages);
            disk.MayBeLost(disk.CompleteCommitTicket(pages.CommitTicket)).Should().BeTrue();
            disk.MayBeLost(disk.CompleteCommitTicket(pages.CommitTicket - 1)).Should().BeTrue();
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string('x', 20000) };

        private static EngineState State(LiteEngine engine) => (EngineState)typeof(LiteEngine)
            .GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);

        private static async Task<Exception> Ends(Task<Exception> task)
        {
            (await Task.WhenAny(task, Task.Delay(Bound))).Should().BeSameAs(task);
            return await task;
        }
    }
}
#endif
