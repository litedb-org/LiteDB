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

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// One writer's automatic checkpoint fails while another writer's grouped commit waits for its sync
    /// (#2821). The second commit is reported as saved exactly when a sync covered it: its own, or the
    /// checkpoint's sync of the whole log. The next open must find every commit that was reported as saved.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitFailedCheckpoint_Tests
    {
        private const string Failure = "injected checkpoint failure";
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

        [Theory]
        // The checkpoint synced the log with the waiting commit in it, then failed in the data file.
        [InlineData(false, "data-write", true)]
        // The checkpoint failed before it synced anything: nobody knows about the waiting commit.
        [InlineData(false, "before-sync", false)]
        // The waiting commit's own sync was running and succeeded.
        [InlineData(true, "data-write", true)]
        [InlineData(true, "before-sync", true)]
        // The checkpoint's sync of the log failed: the system reports lost writes once, so a sync that
        // succeeds beside it proves nothing.
        [InlineData(true, "log-sync", false)]
        [InlineData(false, "log-sync", false)]
        // The checkpoint's first sync of the log covered it; the one after its journal failed.
        [InlineData(false, "second-log-sync", true)]
        // It was still running when the waiting commit's own sync ended.
        [InlineData(true, "overlapping-log-sync", false)]
        // It failed after the waiting commit's own sync had ended, with nothing running beside that one.
        [InlineData(true, "later-log-sync", true)]
        // The checkpoint found a damaged file: what a sync covered may be unreadable too.
        [InlineData(true, "damage", false)]
        [InlineData(false, "damage", false)]
        public async Task Waiting_commit_is_saved_only_if_a_sync_covered_it(bool syncing, string failure, bool saved)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("first").Insert(Row(0));
                db.GetCollection("second").Insert(Row(0));
                db.CheckpointSize = 1;
            }

            Exception first, second;
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var open = new ManualResetEventSlim())
            using (var commit = new ManualResetEventSlim())
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var ended = new ManualResetEventSlim())
            {
                Thread waiter = null;
                var failed = 0;
                var passed = 0;
                long before = 0, after = 0, rewritten = long.MaxValue;
                var disk = Issue2821SavedCommit_Tests.Disk(engine);
                disk.LogRewritten = (position, all) => { if (all) rewritten = Math.Min(rewritten, position); };
                var holdAt = failure == "later-log-sync" ? "wal-after-durable-flush" : syncing ? null : "wal-before-durable-flush";
                void Hold()
                {
                    if (Thread.CurrentThread != waiter) return;
                    held.Set();
                    release.Wait(Bound).Should().BeTrue();
                }
                var waiting = GroupCommitBarrierGate.Run(() =>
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
                    if (point == holdAt) Hold();
                    if (point == "wal-after-durable-flush" && Thread.CurrentThread == waiter) ended.Set();
                };
                NativeFileSync.SimulateErrno = path =>
                {
                    if (path != log) return 0;
                    if (Thread.CurrentThread == waiter) { if (syncing && holdAt == null) Hold(); return 0; }
                    // It waits for the sync that runs beside it, before it builds on the log.
                    if (syncing && commit.IsSet && !failure.EndsWith("log-sync")) release.Set();
                    if (!failure.EndsWith("log-sync") || !commit.IsSet) return 0;
                    if (failure == "overlapping-log-sync")
                    {
                        release.Set();
                        ended.Wait(Bound).Should().BeTrue();
                    }
                    if (failure == "second-log-sync" && ++passed == 1) return 0;
                    Interlocked.Increment(ref failed);
                    return 5;
                };
                engine.SimulateDataWriteFail = page =>
                {
                    if (failure == "damage" && Interlocked.Increment(ref failed) > 0)
                        throw new LiteException(LiteException.CHECKSUM_MISMATCH, Failure);
                    if (failure == "data-write" && Interlocked.Increment(ref failed) > 0) throw new IOException(Failure);
                };
                engine.CheckpointStage = stage =>
                {
                    if (stage == "before-commit-lock")
                    {
                        before = disk.GetFileLength(FileOrigin.Log);
                        commit.Set();
                        held.Wait(Bound).Should().BeTrue("the second commit is in the log and waits for its sync");
                        after = disk.GetFileLength(FileOrigin.Log);
                    }
                    if (stage == "before-index-lock" && failure == "before-sync")
                    {
                        Interlocked.Increment(ref failed);
                        throw new IOException(Failure);
                    }
                };
                try
                {
                    var checkpointing = GroupCommitBarrierGate.Run(() => db.GetCollection("first").Insert(Row(1)));
                    // The engine is stopped, and its teardown waits for the sync that the second commit holds.
                    SpinWait.SpinUntil(() => engine.StorageUncertain, Bound).Should().BeTrue();
                    failed.Should().Be(1, "the first writer's checkpoint met the failure");
                    release.Set();
                    first = await Ends(checkpointing);
                    second = await Ends(waiting);
                    if (!failure.EndsWith("log-sync")) rewritten.Should().Be(long.MaxValue, "no sync failed");
                    else if (saved) rewritten.Should().Be(after, "what a sync confirmed is never overwritten");
                    else rewritten.Should().BeLessThanOrEqualTo(before, "the next sync must cover it");
                }
                finally
                {
                    release.Set();
                    commit.Set();
                    NativeFileSync.SimulateErrno = null;
                }
                Action next = () => db.GetCollection("first").Insert(Row(2));
                if (failure == "damage") next.Should().Throw<LiteException>().WithMessage(Failure);
                else next.Should().Throw<IOException>().WithMessage("Engine closed after an I/O failure*");
            }

            if (failure == "damage") first.Should().BeAssignableTo<LiteException>("damage is never hidden");
            else first.Should().BeNull("the first commit was synced before its checkpoint began");
            if (saved) second.Should().BeNull("a sync covered the second commit");
            else second.Should().BeAssignableTo<IOException>("no sync is known to cover the second commit");

            using var reopened = new LiteDatabase(file.Filename);
            Ids(reopened, "first").Should().Equal(0, 1);
            if (saved) Ids(reopened, "second").Should().Equal(0, 1);
            else Ids(reopened, "second").First().Should().Be(0);
        }

        /// <summary>
        /// The system reports lost writes once per open file, here to the waiting commit's own sync. The
        /// checkpoint's sync of the same file then succeeds without them: it must not count for that commit.
        /// </summary>
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, true)]
        // Its own sync began only after the checkpoint's: what that one covered is saved.
        [InlineData(false, false)]
        public async Task Commit_whose_own_sync_failed_is_saved_only_by_an_earlier_sync(bool checkpointFails, bool beside)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("first").Insert(Row(0));
                db.GetCollection("second").Insert(Row(0));
                db.CheckpointSize = 1;
            }

            Exception first, second;
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var open = new ManualResetEventSlim())
            using (var commit = new ManualResetEventSlim())
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                Thread waiter = null;
                int failed = 0, covered = 0;
                long before = 0, rewritten = long.MaxValue;
                var disk = Issue2821SavedCommit_Tests.Disk(engine);
                disk.LogRewritten = (position, all) => { if (all) rewritten = Math.Min(rewritten, position); };
                var waiting = GroupCommitBarrierGate.Run(() =>
                {
                    waiter = Thread.CurrentThread;
                    db.BeginTrans().Should().BeTrue();
                    db.GetCollection("second").Insert(Row(1));
                    open.Set();
                    commit.Wait(Bound).Should().BeTrue();
                    db.Commit().Should().BeTrue();
                });
                open.Wait(Bound).Should().BeTrue();
                NativeFileSync.SimulateErrno = path =>
                {
                    if (path != log) return 0;
                    if (Thread.CurrentThread != waiter)
                    {
                        if (!held.IsSet) return 0;
                        Interlocked.Increment(ref covered);
                        // It waits for the one beside it, to know what its own success is worth.
                        if (beside) release.Set();
                        return 0;
                    }
                    failed++;
                    if (beside) Hold();
                    return 5;
                };
                void Hold()
                {
                    held.Set();
                    release.Wait(Bound).Should().BeTrue();
                }
                if (!beside) engine.SimulateCrashPoint = point =>
                {
                    if (Thread.CurrentThread == waiter && point == "wal-before-durable-flush") Hold();
                };
                if (checkpointFails) engine.SimulateDataWriteFail = page => throw new IOException(Failure);
                engine.CheckpointStage = stage =>
                {
                    if (stage != "before-commit-lock" || commit.IsSet) return;
                    before = disk.GetFileLength(FileOrigin.Log);
                    commit.Set();
                    held.Wait(Bound).Should().BeTrue("the second commit is in the log and syncs it");
                };
                try
                {
                    var checkpointing = GroupCommitBarrierGate.Run(() => db.GetCollection("first").Insert(Row(1)));
                    if (checkpointFails) SpinWait.SpinUntil(() => engine.StorageUncertain, Bound).Should().BeTrue();
                    else (await Task.WhenAny(checkpointing, Task.Delay(Bound))).Should().BeSameAs(checkpointing);
                    covered.Should().BeGreaterThan(0, "the checkpoint synced the log with the second commit in it");
                    release.Set();
                    first = await Ends(checkpointing);
                    second = await Ends(waiting);
                    failed.Should().Be(1);
                    if (checkpointFails) rewritten.Should().BeLessThanOrEqualTo(before,
                        "the failure was for the second commit too, so it is written again for the next sync");
                }
                finally
                {
                    release.Set();
                    commit.Set();
                    NativeFileSync.SimulateErrno = null;
                }
            }

            first.Should().BeNull("the first commit was synced before its checkpoint began");
            if (beside) second.Should().BeAssignableTo<IOException>("the second commit's own sync failed");
            else second.Should().BeNull("the checkpoint's sync covered it before its own began");
            using var reopened = new LiteDatabase(file.Filename);
            Ids(reopened, "first").Should().Equal(0, 1);
            if (beside) Ids(reopened, "second").First().Should().Be(0);
            else Ids(reopened, "second").Should().Equal(0, 1);
        }

        /// <summary>
        /// The waiting commit's sync fails while a checkpoint holds the log's writer, so that the engine cannot stop
        /// yet. The checkpoint must not overwrite the data from a log that may have lost pages.
        /// </summary>
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(6)] // the last one before the data
        public async Task Checkpoint_writes_no_data_after_the_sync_of_a_commit_failed(int sync)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("rows").Insert(Row(0));
            var disk = Issue2821SavedCommit_Tests.Disk(engine);
            bool Noted() => typeof(DiskService).GetField("_logSyncFailure", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(disk) != null;
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Thread waiter = null;
            int syncs = 0, writes = 0;
            NativeFileSync.SimulateErrno = path =>
            {
                if (path != log) return 0;
                if (Thread.CurrentThread != waiter)
                {
                    if (++syncs != sync) return 0;
                    release.Set();
                    SpinWait.SpinUntil(Noted, Bound).Should().BeTrue();
                    return 0;
                }
                return 5;
            };
            engine.SimulateCrashPoint = point =>
            {
                if (point != "wal-before-durable-flush" || Thread.CurrentThread != waiter) return;
                held.Set();
                release.Wait(Bound).Should().BeTrue();
            };
            engine.SimulateDataWriteFail = page => writes++;
            try
            {
                var waiting = GroupCommitBarrierGate.Run(() =>
                {
                    waiter = Thread.CurrentThread;
                    db.GetCollection("rows").Insert(Row(1));
                });
                held.Wait(Bound).Should().BeTrue();
                var checkpointing = GroupCommitBarrierGate.Run(() => engine.Checkpoint());
                (await Ends(checkpointing)).Should().BeAssignableTo<IOException>().Which.Message.Should().Contain("Device sync of");
                var commit = await Ends(waiting);
                if (sync > 1) commit.Should().BeNull("the checkpoint's first sync covered it");
                else commit.Should().BeAssignableTo<IOException>();
                Action next = () => db.GetCollection("rows").Count();
                next.Should().Throw<IOException>("every later call names the cause").WithMessage("*Device sync of*");
                writes.Should().Be(0);
                syncs.Should().Be(sync, "a failed sync is not tried again");
            }
            finally
            {
                release.Set();
                NativeFileSync.SimulateErrno = null;
            }
        }

        /// <summary>
        /// The same for the sync of the directory that holds the log's name, on an engine that never synced it:
        /// whichever thread gets the failure, the other one's success does not count. Control: none fails, and the
        /// checkpoint's sync of log and name covers the commit before its own. "later": the commit's own sync ends
        /// first, while the one that fails is still running.
        /// </summary>
        [Theory]
        [InlineData("own")]
        [InlineData("checkpoint")]
        [InlineData("later")]
        [InlineData(null)]
        public async Task Failed_directory_sync_is_not_undone_by_one_that_succeeds(string failing)
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) return; // no directory syncs there
            using var file = new TempFile();
            using (var source = new TempFile())
            using (var db = new LiteDatabase(source.Filename))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(Row(0));
                // A killed process: the log still holds the row, so that the next engine has something to checkpoint.
                File.WriteAllBytes(file.Filename, TempFile.ReadAllBytesShared(source.Filename));
                File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), TempFile.ReadAllBytesShared(FileHelper.GetLogFile(source.Filename)));
            }
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var held = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            using (var ended = new ManualResetEventSlim())
            using (var beside = new ManualResetEventSlim())
            using (var stopped = new ManualResetEventSlim())
            {
                Thread waiter = null;
                var covered = 0;
                var ownFails = failing == "own";
                if (ownFails) engine.SimulateDataWriteFail = page => throw new IOException(Failure);
                // Right after the log's name: no other sync of the log comes between.
                if (failing == null) NativeFileSync.SimulateErrno = path =>
                    path == file.Filename && Volatile.Read(ref covered) > 0 ? 5 : 0;
                NativeFileSync.SimulateDirectoryErrno = path =>
                {
                    if (Thread.CurrentThread != waiter)
                    {
                        Interlocked.Increment(ref covered);
                        if (failing != null)
                        {
                            release.Set();
                            (failing == "later" ? ended : beside).Wait(Bound).Should().BeTrue();
                        }
                        return failing == "checkpoint" || failing == "later" ? 5 : 0;
                    }
                    beside.Set();
                    if (failing == "checkpoint") stopped.Wait(Bound).Should().BeTrue();
                    return ownFails ? 5 : 0;
                };
                engine.SimulateCrashPoint = point =>
                {
                    if (Thread.CurrentThread != waiter) return;
                    if (point == "wal-before-durable-flush") Hold();
                    if (point == "wal-after-durable-flush") ended.Set();
                };
                void Hold()
                {
                    held.Set();
                    release.Wait(Bound).Should().BeTrue();
                }
                try
                {
                    var waiting = GroupCommitBarrierGate.Run(() =>
                    {
                        waiter = Thread.CurrentThread;
                        db.GetCollection("rows").Insert(Row(1));
                    });
                    held.Wait(Bound).Should().BeTrue();
                    var checkpointing = GroupCommitBarrierGate.Run(() => engine.Checkpoint());
                    SpinWait.SpinUntil(() => engine.StorageUncertain, Bound).Should().BeTrue();
                    covered.Should().BeGreaterThan(0, "the checkpoint synced the log and its name");
                    stopped.Set();
                    release.Set();
                    (await Ends(checkpointing)).Should().BeAssignableTo<IOException>();
                    var commit = await Ends(waiting);
                    if (failing == null) commit.Should().BeNull();
                    else commit.Should().BeAssignableTo<IOException>("a sync of the log's name failed");
                }
                finally
                {
                    stopped.Set();
                    release.Set();
                    NativeFileSync.SimulateErrno = null;
                    NativeFileSync.SimulateDirectoryErrno = null;
                }
            }
            using var reopened = new LiteDatabase(file.Filename);
            Ids(reopened, "rows").First().Should().Be(0);
        }

        private static int[] Ids(LiteDatabase db, string name) =>
            db.GetCollection(name).Query().OrderBy("_id").ToArray().Select(x => x["_id"].AsInt32).ToArray();

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string('x', 6000) };

        private static async Task<Exception> Ends(Task<Exception> task)
        {
            (await Task.WhenAny(task, Task.Delay(Bound))).Should().BeSameAs(task);
            return await task;
        }
    }
}
#endif
