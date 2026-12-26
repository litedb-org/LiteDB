#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileGroupDowngrade_Tests
    {
        private const int ENOTSUP = 95; // 45 on macOS

        /// <summary>
        /// A failure stops the engine between a commit's sync and its publication (#2821). The commit is saved and
        /// reported so; the stopped engine leaves its publication to the next opener's recovery.
        /// </summary>
        [OneFileTheory]
        [InlineData(null, true)]
        [InlineData("secret", true)] // no commit group
        [InlineData(null, false)]
        [InlineData(null, true, true)] // another thread recorded it, and is about to stop the engine
        public void Commit_written_before_a_failure_stops_the_engine_is_reported_as_saved(string password, bool durable, bool recorded = false)
        {
            using var files = new SharedOneFilePublicationFixture(password);
            var settings = files.Settings;
            settings.DurableCommits = durable;
            using (var engine = new SharedEngine(settings))
            using (var shared = new LiteDatabase(engine, disposeOnClose: false))
            {
                shared.BeginTrans().Should().BeTrue(); // retain native main + WRITE
                var core = Core(engine);
                core.Rollback().Should().BeTrue();
                using var db = new LiteDatabase(core, disposeOnClose: false);
                db.CheckpointSize = 0;
                var state = State(core);
                var failure = LiteDB.Tests.Issues.Issue2821FailedSync_Tests.CannotWrite("full") /* another thread's */;
                var stopped = false;
                state.AtCrashPoint = stage =>
                {
                    if (stage == "wal-after-durable-flush" || stage == "wal-before-index-confirmation" && (password != null || !durable))
                    {
                        if (recorded) state.Disk.RecordWriteFailure("A write", failure);
                        stopped |= recorded || state.BeginStop(failure);
                    }
                };
                db.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue();
                stopped.Should().BeTrue();
                if (recorded) state.BeginStop(failure);
                state.CompleteStop(failure, true);
                try { shared.Rollback(); } catch (IOException) { }
            }
            using var cold = new LiteDatabase(new ConnectionString { Filename = files.Filename, Password = password });
            Verify(cold, 1);
        }

        [OneFileTheory]
        [InlineData(0, "follower", null)]
        [InlineData(22, "follower", null)]
        [InlineData(ENOTSUP, "follower", null)]
        [InlineData(22, "noop", null)]
        [InlineData(22, "error", null)]
        [InlineData(22, "query", null)]
        [InlineData(22, "noop", "batch")]
        [InlineData(22, "noop", "device")]
        public void Issued_mapped_tickets_complete_after_downgrade_without_publishing_uncovered_versions(
            int errno, string completion, string failure)
        {
            if (errno == ENOTSUP && System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX)) errno = 45;
            using var files = new SharedOneFilePublicationFixture();
            using (var engine = new SharedEngine(files.Settings))
            using (var shared = new LiteDatabase(engine, disposeOnClose: false))
            {
                shared.BeginTrans().Should().BeTrue(); // retain native main + WRITE for this forced schedule
                var core = Core(engine);
                core.Rollback().Should().BeTrue();
                using var db = new LiteDatabase(core, disposeOnClose: false);
                db.CheckpointSize = 0;
                var state = State(core);
                var disk = Field<DiskService>(core, "_disk");
                var group = disk.CommitGroup;
                group.Should().NotBeNull();
                var table = engine.MappedReaderTable;
                var initial = table.Authority.Map.Load(SharedMemoryLayout.CommittedVersion);
                using var leaderCaptured = new ManualResetEventSlim();
                using var resumeLeader = new ManualResetEventSlim();
                using var followerPaused = new ManualResetEventSlim();
                using var resumeFollower = new ManualResetEventSlim();
                var followerThread = 0;
                var syncs = 0;
                var publications = 0;
                state.AtCrashPoint = stage =>
                {
                    var pause = completion == "follower" ? "wal-after-index-confirmation" : "wal-before-ticket-completion";
                    if (stage == pause && Thread.CurrentThread.ManagedThreadId == Volatile.Read(ref followerThread))
                    {
                        followerPaused.Set();
                        resumeFollower.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    }
                    if (stage == "wal-before-batch-flush" && Volatile.Read(ref syncs) == 1 && failure == "batch")
                        throw new IOException("degraded mapped managed flush failure");
                };
                NativeFileSync.SimulateErrno = path =>
                {
                    if (path != files.Log) return 0;
                    var number = Interlocked.Increment(ref syncs);
                    if (number == 1)
                    {
                        leaderCaptured.Set();
                        resumeLeader.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    }
                    return number > 1 && failure == "device" ? 5 : errno;
                };
                Action<string> observe = stage =>
                {
                    if (stage != "commit-version") return;
                    Volatile.Read(ref syncs).Should().BeGreaterThan(0);
                    errno.Should().Be(0, "unsupported device sync must retain the mapped recovery fence");
                    Interlocked.Increment(ref publications);
                };
                Task<Exception> leader = null, follower = null;
                try
                {
                    leader = Start(() => db.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue(), observe);
                    leaderCaptured.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    follower = Start(() =>
                    {
                        Volatile.Write(ref followerThread, Thread.CurrentThread.ManagedThreadId);
                        db.GetCollection("docs").Update(Row(2, 2)).Should().BeTrue();
                    }, observe);
                    followerPaused.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    table.Authority.Map.Load(SharedMemoryLayout.CommittedVersion).Should().Be(initial);
                    resumeLeader.Set();
                    Finish(leader).Should().BeNull();
                    group.PendingVersions.Should().NotBeEmpty();
                    if (errno == 0) publications.Should().BeGreaterThan(0);
                    else
                    {
                        disk.CommitGroup.Should().BeNull();
                        disk.IsLogFlushDurable.Should().BeFalse();
                        table.Authority.Map.Load(SharedMemoryLayout.CommittedVersion).Should().Be(initial);
                        Fenced(table);
                    }
                    if (completion != "follower")
                    {
                        var length = disk.GetFileLength(FileOrigin.Log);
                        Action dependent = () => Complete(db, core, completion);
                        SharedMemoryReaderTable.PublicationStage = observe;
                        try
                        {
                            if (failure == null) dependent();
                            else dependent.Should().Throw<IOException>();
                        }
                        finally { SharedMemoryReaderTable.PublicationStage = null; }
                        var grown = disk.GetFileLength(FileOrigin.Log);
                        if (completion == "error") PageReturns(disk, length, grown).Should().BeInRange(1, 2);
                        else grown.Should().Be(length);
                    }
                    resumeFollower.Set();
                    var error = Finish(follower);
                    if (failure == null)
                    {
                        error.Should().BeNull();
                        group.PendingVersions.Should().BeEmpty();
                        disk.CommitReadVersionLimit.Should().Be(int.MaxValue);
                        Volatile.Read(ref syncs).Should().Be(2);
                        VerifyRows(db, true);
                    }
                    else
                    {
                        error.Should().BeAssignableTo<IOException>();
                        state.Stopped.Should().BeTrue();
                    }
                    if (errno != 0)
                    {
                        publications.Should().Be(0);
                        table.Authority.Map.Load(SharedMemoryLayout.CommittedVersion).Should().Be(initial);
                        Fenced(table);
                    }
                    // Capture before rollback/disposal can add a barrier or
                    // checkpoint. This models restart from surviving OS cache.
                    using var saved = new TempFile();
                    File.WriteAllBytes(saved.Filename, TempFile.ReadAllBytesShared(files.Filename));
                    File.WriteAllBytes(FileHelper.GetLogFile(saved.Filename), TempFile.ReadAllBytesShared(files.Log));
                    for (var repeat = 0; repeat < 2; repeat++)
                    {
                        using var recovered = new LiteDatabase(saved.Filename);
                        VerifyRows(recovered, failure == null);
                        recovered.Checkpoint();
                    }
                }
                finally
                {
                    resumeLeader.Set(); resumeFollower.Set();
                    if (leader != null) Finish(leader);
                    if (follower != null) Finish(follower);
                    state.AtCrashPoint = null;
                    NativeFileSync.SimulateErrno = null;
                    try { shared.Rollback(); } catch (IOException) when (failure != null) { }
                }
            }
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var cold = new LiteDatabase(files.Filename);
                VerifyRows(cold, failure == null);
                cold.Checkpoint();
            }
        }

        private static void Complete(LiteDatabase db, LiteEngine core, string operation)
        {
            if (operation == "noop") db.GetCollection("docs").Delete(999).Should().BeFalse();
            else if (operation == "error")
            {
                // AddNode reserves index space before its unique-key check, and the
                // node's skip-list level is random: this insert may reserve a page.
                Duplicate(db, Row(2, 2));
                // A data block larger than any free slot always reserves a new page,
                // so a rollback page return runs behind the paused ticket every time.
                var large = Row(2, 2);
                large["payload"] = new string('x', 3 * Constants.PAGE_SIZE);
                Duplicate(db, large);
            }
            else
            {
                using var reader = core.Query("docs", new Query { ForUpdate = true });
                var count = 0;
                while (reader.Read()) count++;
                count.Should().Be(160);
            }
        }

        private static void Duplicate(LiteDatabase db, BsonDocument row)
        {
            Action insert = () => db.GetCollection("docs").Insert(row);
            insert.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
        }

        // The only WAL growth a failed dependent insert may cause is its rollback's
        // page return (TransactionService.ReturnNewPages): per rollback, one new,
        // self-confirmed transaction of Empty pages ending in the header. After the
        // downgrade it must not publish a mapped version (observe, Fenced).
        private static int PageReturns(DiskService disk, long start, long end)
        {
            ((end - start) % Constants.PAGE_SIZE).Should().Be(0);
            var log = disk.ReadFull(FileOrigin.Log).Select(page => new
            {
                page.Position,
                PageID = page.ReadUInt32(BasePage.P_PAGE_ID),
                Type = (PageType)page[BasePage.P_PAGE_TYPE],
                Transaction = page.ReadUInt32(BasePage.P_TRANSACTION_ID),
                Confirmed = page.ReadBool(BasePage.P_IS_CONFIRMED)
            }).ToList();
            var frames = log.Where(frame => frame.Position >= start && frame.Position < end).OrderBy(frame => frame.Position).ToList();
            frames.Select(frame => frame.Position).Should().Equal(Enumerable.Range(0, (int)((end - start) / Constants.PAGE_SIZE))
                .Select(index => start + (long)index * Constants.PAGE_SIZE));
            var seen = new System.Collections.Generic.HashSet<uint>(log.Where(frame => frame.Position < start).Select(frame => frame.Transaction));
            var returns = 0;
            for (var index = 0; index < frames.Count; returns++)
            {
                var transaction = frames[index].Transaction;
                seen.Add(transaction).Should().BeTrue("each page return is a new WAL transaction");
                var empty = index;
                for (; index < frames.Count && frames[index].Type == PageType.Empty; index++)
                {
                    frames[index].Transaction.Should().Be(transaction);
                    frames[index].Confirmed.Should().BeFalse();
                }
                index.Should().BeGreaterThan(empty, "a page return writes the reserved pages as Empty");
                index.Should().BeLessThan(frames.Count, "a page return ends in its confirming header");
                frames[index].PageID.Should().Be(0);
                frames[index].Type.Should().Be(PageType.Header);
                frames[index].Transaction.Should().Be(transaction);
                frames[index].Confirmed.Should().BeTrue();
                index++;
            }
            return returns;
        }

        private static void VerifyRows(LiteDatabase db, bool followerAcknowledged)
        {
            var second = db.GetCollection("docs").FindById(2)["value"].AsInt32;
            if (followerAcknowledged) second.Should().Be(2);
            else second.Should().BeOneOf(0, 2); // failed completion has an unknown, whole-transaction outcome
            var expected = Enumerable.Range(1, 160).Select(id => Row(id, id == 1 ? 1 : id == 2 ? second : 0)).ToArray();
            db.GetCollection("docs").FindAll().Should().BeEquivalentTo(expected);
            foreach (var value in new[] { 0, 1, 2 })
                db.GetCollection("docs").Find(Query.EQ("value", value)).Should().BeEquivalentTo(expected.Where(row => row["value"] == value));
            foreach (var row in expected) Assert.Equal<BsonValue>(row, db.GetCollection("docs").FindById(row["_id"]));
            db.GetCollection("sentinel").FindAll().Should().BeEquivalentTo(new[] { Row(42, 9) });
        }

        private static Exception Finish(Task<Exception> task)
        {
            task.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
            return task.GetAwaiter().GetResult();
        }

        private static Task<Exception> Start(Action action, Action<string> observer) => Task.Factory.StartNew(() =>
        {
            SharedMemoryReaderTable.PublicationStage = observer;
            try { action(); return null; }
            catch (Exception error) { return error; }
            finally { SharedMemoryReaderTable.PublicationStage = null; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}
#endif
