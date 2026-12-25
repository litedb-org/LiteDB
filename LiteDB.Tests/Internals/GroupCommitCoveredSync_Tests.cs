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
                db.CheckpointSize = 0;
                db.GetCollection("first").Insert(Row(0));
                db.GetCollection("second").Insert(Row(0));
                Thread leader = null, follower = null;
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
                    if (failure != "own-sync") SpinWait.SpinUntil(() => engine.StorageUncertain, Bound).Should().BeTrue();
                    else (await Ends(checkpoint)).Should().BeNull();
                    covered.Should().BeGreaterThan(0);
                    release.Set();
                    (await Ends(first)).Should().BeNull();
                    (await Ends(second)).Should().BeNull("a sync covered it, and no sync beside that one failed");
                    if (failure != "own-sync") (await Ends(checkpoint)).Should().BeAssignableTo<IOException>();
                    own.Should().Be(failure == "own-sync" ? 1 : 0);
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
        /// A reader keeps the checkpoint partial, which raises the file's format in the header, between syncs of the
        /// log. When a commit's sync beside one of them got the failure, that one's success proves nothing: the
        /// header stays as it is.
        /// </summary>
        [Theory]
        [InlineData(1, false)]
        [InlineData(2, false)]
        // The header is written: only the syncs that follow it are left.
        [InlineData(3, true)]
        [InlineData(4, true)]
        [InlineData(5, true)]
        [InlineData(6, true)]
        public async Task Format_promotion_writes_no_header_after_the_sync_of_a_commit_failed(int sync, bool promoted)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var reading = new ManualResetEventSlim();
            using var read = new ManualResetEventSlim();
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            db.CheckpointSize = 0;
            var rows = db.GetCollection("rows");
            for (var id = 1; id <= 3; id++) rows.Insert(Row(id));
            var reader = GroupCommitBarrierGate.Run(() =>
            {
                using var cursor = engine.Query("rows", new Query());
                cursor.Read().Should().BeTrue();
                reading.Set();
                read.Wait(Bound).Should().BeTrue();
            });
            reading.Wait(Bound).Should().BeTrue();
            for (var id = 1; id <= 3; id++) rows.Update(Row(id)).Should().BeTrue();

            var disk = Disk(engine);
            bool Noted() => typeof(DiskService).GetField("_logSyncFailure", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(disk) != null;
            var before = Header(file.Filename);
            byte[] seen = null;
            Thread waiter = null;
            var syncs = 0;
            NativeFileSync.SimulateErrno = path =>
            {
                if (path != log) return 0;
                if (Thread.CurrentThread == waiter)
                {
                    held.Set();
                    release.Wait(Bound).Should().BeTrue();
                    return EIO;
                }
                if (++syncs != sync) return 0;
                release.Set();
                SpinWait.SpinUntil(Noted, Bound).Should().BeTrue();
                seen = Header(file.Filename);
                return 0;
            };
            try
            {
                var waiting = GroupCommitBarrierGate.Run(() =>
                {
                    waiter = Thread.CurrentThread;
                    rows.Insert(Row(4));
                });
                held.Wait(Bound).Should().BeTrue();
                (await Ends(GroupCommitBarrierGate.Run(() => engine.Checkpoint()))).Should().BeAssignableTo<IOException>();
                (await Ends(waiting)).Should().BeAssignableTo<IOException>();
                syncs.Should().Be(sync, "a failed sync is not tried again");
                (seen[HeaderPage.P_FILE_VERSION] != before[HeaderPage.P_FILE_VERSION]).Should().Be(promoted);
                Header(file.Filename).SequenceEqual(seen).Should().BeTrue("nothing is written over the header after the failure");
            }
            finally
            {
                release.Set();
                read.Set();
                NativeFileSync.SimulateErrno = null;
                await Ends(reader);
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

        private static async Task<Exception> Ends(Task<Exception> task)
        {
            (await Task.WhenAny(task, Task.Delay(Bound))).Should().BeSameAs(task);
            return await task;
        }
    }
}
#endif
