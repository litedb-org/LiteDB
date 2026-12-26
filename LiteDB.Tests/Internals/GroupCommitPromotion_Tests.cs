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
    /// A checkpoint raises the file's format while the sync of a commit fails beside it (#2821): it builds on the log
    /// no further, and the next open finds what was saved.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitPromotion_Tests
    {
        private const int EIO = 5;
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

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
        /// A grouped sync of a commit begins and fails while the checkpoint is at its <paramref name="nth"/> "log" or
        /// "directory" sync, which succeeds, or at another point.
        /// </summary>
        private static async Task PromoteBesideAFailedSync(string where, int nth, bool? promoted)
        {
            using var file = new TempFile();
            using var copy = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            // The checkpoint's first sync of the log covers the commit, once the log's name is synced.
            var saved = where != "directory" && (where != "log" || nth > 1);
            Exception commit;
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
                    return EIO;
                };
                NativeFileSync.SimulateDirectoryErrno = path =>
                {
                    Reached("directory");
                    return 0;
                };
                engine.SimulateCrashPoint = point =>
                {
                    Reached(point);
                    if (point != "wal-before-durable-flush" || Thread.CurrentThread != waiter) return;
                    held.Set();
                    release.Wait(Bound).Should().BeTrue();
                };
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
                    commit = await Ends(waiting);
                    if (saved) commit.Should().BeNull("an earlier sync of the checkpoint covered it");
                    else commit.Should().BeAssignableTo<IOException>();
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
                    if (saved) found.Length.Should().Be(4);
                    else found.Length.Should().BeInRange(3, 4, "the commit whose sync failed may be there");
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

        private static async Task<Exception> Ends(Task<Exception> task)
        {
            (await Task.WhenAny(task, Task.Delay(Bound))).Should().BeSameAs(task);
            return await task;
        }
    }
}
#endif
