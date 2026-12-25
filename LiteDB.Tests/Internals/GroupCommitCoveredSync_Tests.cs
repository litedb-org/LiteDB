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

        /// <summary>
        /// A reader keeps the checkpoint partial, which raises the file's format in the header, between syncs of the
        /// log. When a commit's sync beside one of them got the failure, that one's success proves nothing: the
        /// header stays as it is, and the next open finds every earlier commit.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        // The header is written: only the syncs that follow it are left.
        [InlineData(3, true)]
        [InlineData(4, true)]
        [InlineData(5, true)]
        [InlineData(6, true)]
        [InlineData(7, true)]
        [InlineData(8, true)]
        public Task Format_promotion_writes_no_header_after_a_noted_failed_sync(int sync, bool promoted) =>
            PromoteBesideAFailedSync("log", sync, promoted);

        /// <summary>The same during the sync of the log's name, by an engine that never synced it.</summary>
        [Fact]
        public Task Format_promotion_writes_no_header_after_a_failed_sync_beside_that_of_the_logs_name() =>
            PromoteBesideAFailedSync("directory", 1, promoted: false);

        /// <summary>The failure comes between two syncs of the checkpoint: it does not sync the log again.</summary>
        [Theory]
        [InlineData("promotion-before-header-write")]
        [InlineData("promotion-before-journal-retire-flush")]
        [InlineData("checkpoint-before-page-write")]
        public Task Checkpoint_does_not_sync_the_log_after_a_noted_failed_sync(string point) =>
            PromoteBesideAFailedSync(point, 1, promoted: null);

        /// <summary>
        /// Fails the grouped sync of a commit while the checkpoint is at its <paramref name="nth"/> "log" or
        /// "directory" sync, which succeeds, or at another point.
        /// </summary>
        private static async Task PromoteBesideAFailedSync(string where, int nth, bool? promoted)
        {
            using var file = new TempFile();
            using var copy = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var db = new LiteDatabase(file.Filename))
            {
                // A close leaves the log then, so the next engine has something to checkpoint before its first commit.
                db.CheckpointSize = 0;
                if (where == "directory")
                    for (var id = 1; id <= 3; id++) db.GetCollection("rows").Insert(Updated(id));
            }
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var reading = new ManualResetEventSlim())
            using (var read = new ManualResetEventSlim())
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var rows = db.GetCollection("rows");
                if (where != "directory")
                    for (var id = 1; id <= 3; id++) rows.Insert(Row(id));
                var reader = GroupCommitBarrierGate.Run(() =>
                {
                    using var cursor = engine.Query("rows", new Query());
                    cursor.Read().Should().BeTrue();
                    reading.Set();
                    read.Wait(Bound).Should().BeTrue();
                });
                reading.Wait(Bound).Should().BeTrue();
                if (where != "directory")
                    for (var id = 1; id <= 3; id++) rows.Update(Updated(id)).Should().BeTrue();

                var disk = Disk(engine);
                bool Noted() => typeof(DiskService).GetField("_logSyncFailure", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(disk) != null;
                var before = Header(file.Filename);
                byte[] seen = null;
                Thread waiter = null, checkpointer = null;
                int reached = 0, later = 0;
                void Reached(string here)
                {
                    if (Thread.CurrentThread != checkpointer) return;
                    if (seen != null && here == "log") later++;
                    if (here != where || ++reached != nth) return;
                    release.Set();
                    SpinWait.SpinUntil(Noted, Bound).Should().BeTrue();
                    seen = Header(file.Filename);
                }
                NativeFileSync.SimulateErrno = path =>
                {
                    if (path != log) return 0;
                    if (Thread.CurrentThread != waiter)
                    {
                        Reached("log");
                        return 0;
                    }
                    held.Set();
                    release.Wait(Bound).Should().BeTrue();
                    return EIO;
                };
                NativeFileSync.SimulateDirectoryErrno = path =>
                {
                    Reached("directory");
                    return 0;
                };
                engine.SimulateCrashPoint = Reached;
                try
                {
                    var waiting = GroupCommitBarrierGate.Run(() =>
                    {
                        waiter = Thread.CurrentThread;
                        rows.Insert(Row(4));
                    });
                    held.Wait(Bound).Should().BeTrue();
                    (await Ends(GroupCommitBarrierGate.Run(() =>
                    {
                        checkpointer = Thread.CurrentThread;
                        engine.Checkpoint();
                    }))).Should().BeAssignableTo<IOException>();
                    (await Ends(waiting)).Should().BeAssignableTo<IOException>();
                    seen.Should().NotBeNull("the checkpoint came to " + where);
                    later.Should().Be(0, "a failed sync is not tried again");
                    if (promoted != null)
                    {
                        (seen[HeaderPage.P_FILE_VERSION] != before[HeaderPage.P_FILE_VERSION]).Should().Be(promoted.Value);
                        Header(file.Filename).SequenceEqual(seen).Should().BeTrue("nothing is written over the header after the failure");
                    }
                    // As a killed process leaves them.
                    File.WriteAllBytes(copy.Filename, TempFile.ReadAllBytesShared(file.Filename));
                    File.WriteAllBytes(FileHelper.GetLogFile(copy.Filename), TempFile.ReadAllBytesShared(FileHelper.GetLogFile(file.Filename)));
                }
                finally
                {
                    release.Set();
                    read.Set();
                    NativeFileSync.SimulateErrno = null;
                    NativeFileSync.SimulateDirectoryErrno = null;
                    await Ends(reader);
                }
            }

            foreach (var name in new[] { file.Filename, copy.Filename })
                for (var pass = 0; pass < 2; pass++)
                {
                    using var reopened = new LiteDatabase(name);
                    var found = reopened.GetCollection("rows").Query().OrderBy("_id").ToArray();
                    found.Take(3).Select(x => JsonSerializer.Serialize(x)).Should()
                        .Equal(Enumerable.Range(1, 3).Select(id => JsonSerializer.Serialize(Updated(id))));
                    found.Length.Should().BeInRange(3, 4, "the commit whose sync failed may be there");
                    reopened.Checkpoint();
                }
        }

        private static byte[] Header(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[Constants.PAGE_SIZE];
            file.ReadExactly(header);
            return header;
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string('x', 20000) };

        private static BsonDocument Updated(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string('y', 20000) };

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
