#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using LiteDB.Utils;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// A checkpoint publishes its header journal over a WAL whose newest commits no caller
    /// was told about yet (grouped tickets still pending) or that only reached the OS cache
    /// (DurableCommits=false). Power is lost while the checkpoint overwrites the primary and
    /// its header tears: recovery then has to accept that journal by verifying the bound WAL.
    /// </summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitJournalAuthority_Tests
    {
        private const int Writers = 4;

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Journal_over_unacknowledged_commits_recovers_a_torn_primary_header(bool durable)
        {
            using var file = new TempFile();
            var logPath = NativeFileSyncCollection.LogPath(file.Filename);
            var images = new List<(byte[] Data, byte[] Wal, int Acknowledged)>();
            var acknowledgements = 0;
            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, DurableCommits = durable }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                var rows = db.GetCollection("rows");
                rows.EnsureIndex("value");
                rows.Insert(Row(-1));
                db.Checkpoint();
                // Acknowledged and WAL-only: gives a partial checkpoint pages to backfill.
                rows.Insert(Row(0));
                // First invoked after the journal and its barrier, before any data page is overwritten.
                engine.SimulateDataWriteFail = _ => images.Add((GroupCommit_Tests.Read(file.Filename),
                    GroupCommit_Tests.Read(logPath), Volatile.Read(ref acknowledgements)));
                if (durable) await CheckpointOverPendingTickets(engine, db, logPath, () => Interlocked.Increment(ref acknowledgements));
                else
                {
                    for (var id = 1; id <= Writers; id++) rows.Insert(Row(id));
                    acknowledgements = Writers;
                    engine.Checkpoint();
                }
            }
            images.Should().NotBeEmpty("the checkpoint must reach its first data page");
            images[0].Acknowledged.Should().Be(durable ? 0 : Writers);
            foreach (var image in new[] { images[0], images[images.Count - 1] }.Distinct())
            {
                CheckJournal(image.Wal);
                foreach (var damage in new[] { "checksum", "zero", "sector" })
                    Verify(Tear(image.Data, damage), image.Wal);
            }
        }

        /// <summary>
        /// One function serves both callers: the checkpoint binds its scan to the indexed
        /// transactions, recovery verifies the same bytes with no expectation at all.
        /// </summary>
        [Fact]
        public void Reused_checkpoint_hash_requires_the_indexed_transactions_and_matches_recovery()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            for (var id = 0; id < 3; id++) db.GetCollection("rows").Insert(Row(id));
            var disk = (DiskService)typeof(LiteEngine).GetField("_disk",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(engine);
            lock (disk.WalWriterLock)
            {
                var transactions = new HashSet<uint>(disk.ReadFull(FileOrigin.Log)
                    .Where(page => page.ReadBool(BasePage.P_IS_CONFIRMED))
                    .Select(page => page.ReadUInt32(BasePage.P_TRANSACTION_ID)));
                transactions.Count.Should().BeGreaterThanOrEqualTo(3);
                disk.TryVerifyCheckpointBody(transactions, out var body).Should().BeTrue();
                var raw = ((ChecksummedWalStream)disk.WalWriterLock).RawStream;
                var header = GroupCommit_Tests.Read(file.Filename).Take(PAGE_SIZE).ToArray();
                HeaderJournal.ComputeVerifiedBody(raw, raw.Length, header, null).Should().Be(body);
                var missing = new HashSet<uint>(transactions.Skip(1));
                var foreign = new HashSet<uint>(transactions) { uint.MaxValue - 7 };
                foreach (var wrong in new[] { missing, foreign })
                {
                    Action verify = () => disk.TryVerifyCheckpointBody(wrong, out _);
                    verify.Should().Throw<PageChecksumException>();
                }
            }
            db.Checkpoint();
            db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().BeEquivalentTo(new[] { 0, 1, 2 });
        }

        private static async Task CheckpointOverPendingTickets(LiteEngine engine, LiteDatabase db, string logPath, Action acknowledged)
        {
            using var firstSync = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var allAppended = new ManualResetEventSlim();
            var appended = 0;
            var syncs = 0;
            var commitThreads = new ConcurrentDictionary<int, byte>();
            EngineState.SimulateProcessCrash = phase =>
            {
                if (phase == "wal-after-index-confirmation" && Interlocked.Increment(ref appended) == Writers) allAppended.Set();
            };
            NativeFileSync.SimulateErrno = path =>
            {
                if (path != logPath) return 0;
                if (!commitThreads.ContainsKey(Thread.CurrentThread.ManagedThreadId))
                {
                    // The checkpoint waits for the leader's sync now. The leader needs the log that the checkpoint
                    // holds, so it still acknowledges nothing.
                    release.Set();
                    return 0;
                }
                if (Interlocked.Increment(ref syncs) != 1) return 0;
                firstSync.Set();
                release.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                return 0;
            };
            Task Start(int id) => Task.Factory.StartNew(() =>
            {
                commitThreads.TryAdd(Thread.CurrentThread.ManagedThreadId, 0);
                try
                {
                    db.GetCollection("rows").Insert(Row(id));
                    acknowledged();
                }
                finally { commitThreads.TryRemove(Thread.CurrentThread.ManagedThreadId, out _); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var tasks = new List<Task>();
            try
            {
                tasks.Add(Start(1));
                firstSync.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                for (var id = 2; id <= Writers; id++) tasks.Add(Start(id));
                allAppended.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue("followers append while the leader syncs");
                // The leader's barrier is held and no follower has one: nothing is acknowledged.
                await Completes(Task.Run(() => engine.Checkpoint()));
                release.IsSet.Should().BeTrue("the checkpoint syncs the log");
                await Completes(Task.WhenAll(tasks));
            }
            finally
            {
                release.Set();
                try { await Completes(Task.WhenAll(tasks)); }
                finally
                {
                    NativeFileSync.SimulateErrno = null;
                    EngineState.SimulateProcessCrash = null;
                }
            }
        }

        /// <summary>The journal ends the WAL and binds every commit before it, acknowledged or not.</summary>
        private static void CheckJournal(byte[] wal)
        {
            long position;
            using (var raw = new MemoryStream(wal))
            using (var factory = new StreamFactory(raw, null))
            using (var stream = factory.GetStream(false, false))
            {
                var journal = HeaderJournal.Read(stream);
                journal.Should().NotBeNull("the image is taken after the journal's barrier");
                journal.Legacy.Should().BeFalse();
                position = journal.Position;
            }
            position.Should().Be(wal.Length - HeaderJournal.Size);
            var confirmed = 0;
            for (var frame = 0L; frame + WalChecksum.FrameSize <= position; frame += WalChecksum.FrameSize)
                confirmed += wal[frame + BasePage.P_IS_CONFIRMED];
            confirmed.Should().Be(1 + Writers, "the seed commit and every writer's commit precede the journal");
            // Independent of how the checkpoint obtained it (its own scan or the reused
            // validation hash): the stored body CRC is the CRC of the physical prefix.
            BitConverter.ToUInt32(wal, checked((int)position) + PAGE_SIZE + 152)
                .Should().Be(~Crc32C.Update(uint.MaxValue, wal, 0, checked((int)position)));
        }

        private static byte[] Tear(byte[] data, string damage)
        {
            var torn = (byte[])data.Clone();
            if (damage == "checksum") torn[BasePage.P_TRANSACTION_ID] ^= 1;
            else if (damage == "zero") Array.Clear(torn, 0, PAGE_SIZE);
            // The first device sector holds every header identity field; the rest is the new page.
            else Array.Clear(torn, 0, 512);
            var page = new BufferSlice(torn, 0, PAGE_SIZE);
            page.ReadUInt32(BasePage.P_TRANSACTION_ID).Should().NotBe(PageChecksum.Compute(page));
            return torn;
        }

        private static void Verify(byte[] data, byte[] wal)
        {
            using var file = new TempFile();
            var log = FileHelper.GetLogFile(file.Filename);
            File.WriteAllBytes(file.Filename, data);
            File.WriteAllBytes(log, wal);
            foreach (var readOnly in new[] { true, true, false, false })
            {
                using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = readOnly }))
                {
                    var rows = db.GetCollection("rows");
                    var expected = Enumerable.Range(-1, Writers + 2).ToArray();
                    rows.FindAll().Select(row => row.ToString()).Should().BeEquivalentTo(
                        expected.Select(id => Row(id).ToString()));
                    foreach (var id in expected)
                        rows.Find(Query.EQ("value", id)).Select(row => row["_id"].AsInt32).Should().Equal(id);
                    if (!readOnly) db.Checkpoint();
                }
                if (readOnly)
                {
                    File.ReadAllBytes(file.Filename).Should().Equal(data);
                    File.ReadAllBytes(log).Should().Equal(wal);
                }
            }
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["value"] = id };

        private static async Task Completes(Task task)
        {
            (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(25)))).Should().BeSameAs(task);
            await task;
        }
    }
}
#endif
