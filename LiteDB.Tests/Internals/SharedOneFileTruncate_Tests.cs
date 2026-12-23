#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A checkpoint of one-file Shared empties the WAL although other processes are attached:
    /// no reader lease of any process under the structural fence is what it needs.
    /// </summary>
    public class SharedOneFileTruncate_Tests
    {
        private static BsonDocument Row(int id, int value) => SharedOneFileTruncateFixture.Row(id, value);
        private static void Verify(LiteDatabase db, int first) => SharedOneFileTruncateFixture.Verify(db, first);

        [OneFileTheory]
        [InlineData(null, false)] [InlineData(null, true)]
        [InlineData("secret", false)] [InlineData("secret", true)]
        public async Task Checkpoint_truncates_next_to_an_attached_process_in_both_directions(string password, bool legacy)
        {
            using var fixture = new SharedOneFileTruncateFixture(password, legacy);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var peer = await fixture.Child();
            (await SharedOneFileTruncateFixture.Ask(peer, "read", "value:")).Should().Be("0");

            db.GetCollection("docs").Update(Row(1, 11));
            SharedOneFileTruncateFixture.Attached(engine.MappedReaderTable).Should().Be(2);
            fixture.Checkpoint(db).Should().Be("truncated");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            Verify(db, 11);
            (await SharedOneFileTruncateFixture.Ask(peer, "read", "value:")).Should().Be("11");

            // The other direction: this process now holds a cached snapshot of the emptied WAL.
            (await SharedOneFileTruncateFixture.Ask(peer, "commit 12", "committed")).Should().BeEmpty();
            (await SharedOneFileTruncateFixture.Ask(peer, "checkpoint", "checkpointed:")).Should().Be("truncated");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            Verify(db, 12);
            peer.Send("exit");
            await peer.Finish();
            engine.Dispose();
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var cold = new LiteDatabase(new LiteEngine(fixture.Files.Settings));
                Verify(cold, 12);
            }
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Switched_off_the_WAL_stays_while_another_process_is_attached(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open(on: false);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var peer = await fixture.Child(on: false);
            db.GetCollection("docs").Update(Row(1, 11));
            fixture.Checkpoint(db).Should().Be("partial:gate");
            fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength);
            Verify(db, 11);
            peer.Send("exit");
            await peer.Finish();
            fixture.Checkpoint(db).Should().Be("truncated");
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Busy_bootstrap_ends_as_a_complete_backfill_and_the_next_attempt_truncates(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 5));
            using var hold = new ManualResetEventSlim();
            using var held = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var bootstrap = fixture.Bootstrap();
                bootstrap.WaitOne();
                held.Set();
                hold.Wait();
                bootstrap.ReleaseMutex();
            });
            holder.Start();
            held.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            try
            {
                fixture.Checkpoint(db).Should().Be("backfilled:bootstrap");
                fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength, "a process that may be attaching keeps the WAL");
                Verify(db, 5);
            }
            finally { hold.Set(); holder.Join(); }
            fixture.Checkpoint(db).Should().Be("truncated");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            Verify(db, 5);
        }

        [OneFileFact]
        public void Bootstrap_is_held_only_around_the_steps_that_remove_WAL_data()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 5));
            bool? beforeLease = null, atReset = null, afterReset = null;
            bool Free()
            {
                var free = false;
                var probe = new Thread(() =>
                {
                    using var bootstrap = fixture.Bootstrap();
                    try { free = bootstrap.WaitOne(0); } catch (AbandonedMutexException) { free = true; }
                    if (free) bootstrap.ReleaseMutex();
                });
                probe.Start();
                probe.Join();
                return free;
            }
            fixture.Stage = stage =>
            {
                // Validation, backfill and both syncs are behind "before-reset-lease".
                if (stage == "before-reset-lease") beforeLease = Free();
                if (stage == "before-reclaim") atReset = Free();
                if (stage == "after-reclaim") afterReset = Free();
            };
            fixture.Checkpoint(db).Should().Be("truncated");
            fixture.Stage = null;
            beforeLease.Should().BeTrue("a process may attach while the checkpoint validates and backfills");
            atReset.Should().BeFalse("nobody attaches while the salt rotates and the log is emptied");
            afterReset.Should().BeFalse();
            Free().Should().BeTrue("the lease ends with the checkpoint");
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Lease_released_during_the_drain_lets_the_same_attempt_truncate(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            // The test decides inside the wait what the readers do: no race with the 10 ms deadline.
            fixture.Drain = 30000;
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var reader = await fixture.Child();
            (await SharedOneFileTruncateFixture.Ask(reader, "hold", "holding:")).Should().Be("0");
            db.GetCollection("docs").Update(Row(1, 7));
            engine.MappedReaderTable.LiveVersions().Should().NotBeEmpty("the other process's lease is visible");
            var waits = 0;
            string released = null;
            fixture.Stage = stage =>
            {
                if (stage != "drain-wait" || waits++ != 0) return;
                released = SharedOneFileTruncateFixture.Ask(reader, "release", "released:").GetAwaiter().GetResult();
            };
            fixture.Checkpoint(db).Should().Be("truncated");
            fixture.Stage = null;
            waits.Should().BeGreaterThan(0, "the attempt found the lease and waited under its fence");
            released.Should().Be("160", "the reader finished its own snapshot before the WAL went");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            Verify(db, 7);
            (await SharedOneFileTruncateFixture.Ask(reader, "read", "value:")).Should().Be("7");
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Lease_that_outlives_the_drain_keeps_the_WAL_and_its_snapshot(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var reader = await fixture.Child();
            (await SharedOneFileTruncateFixture.Ask(reader, "hold", "holding:")).Should().Be("0");
            db.GetCollection("docs").Update(Row(1, 7));
            var waits = 0;
            fixture.Stage = stage => { if (stage == "drain-wait") waits++; };
            var elapsed = Stopwatch.StartNew();
            fixture.Checkpoint(db).Should().Be("partial:lease");
            elapsed.Stop();
            fixture.Stage = null;
            waits.Should().BeGreaterThan(0);
            elapsed.ElapsedMilliseconds.Should().BeGreaterOrEqualTo(WalIndexService.MIN_DRAIN_MILLISECONDS,
                "the attempt waits out its deadline before it gives the WAL up to the lease");
            fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength);
            Verify(db, 7);
            (await SharedOneFileTruncateFixture.Ask(reader, "release", "released:")).Should().Be("160");
            fixture.Checkpoint(db).Should().Be("truncated");
            Verify(db, 7);
        }

        [OneFileFact]
        public async Task Read_that_starts_during_the_drain_waits_and_sees_the_latest_commit()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            // The test decides inside the wait what the readers do: no race with the 10 ms deadline.
            fixture.Drain = 30000;
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var holder = await fixture.Child();
            var late = await fixture.Child();
            (await SharedOneFileTruncateFixture.Ask(late, "read", "value:")).Should().Be("0");
            (await SharedOneFileTruncateFixture.Ask(holder, "hold", "holding:")).Should().Be("0");
            db.GetCollection("docs").Update(Row(1, 9));
            var waits = 0;
            Task<string> answer = null;
            var early = false;
            fixture.Stage = stage =>
            {
                if (stage != "drain-wait" || waits++ != 0) return;
                // The fence is open: this read cannot publish a lease; it queues for the main mutex.
                late.Send("read");
                answer = late.ReadLine(TimeSpan.FromSeconds(20));
                early = answer.Wait(TimeSpan.FromMilliseconds(300));
                SharedOneFileTruncateFixture.Ask(holder, "release", "released:").GetAwaiter().GetResult();
            };
            fixture.Checkpoint(db).Should().Be("truncated");
            fixture.Stage = null;
            early.Should().BeFalse("no read is admitted while the checkpoint holds its fence for the drain");
            (await answer).Should().Be("value:9");
            Verify(db, 9);
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Emptied_log_stays_next_to_an_attached_process_and_goes_with_the_last_one(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var settings = fixture.Settings();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            settings.SharedLogIsEmpty().Should().BeFalse("the pragma change is in the WAL");
            var peer = await fixture.Child();
            db.GetCollection("docs").Update(Row(1, 3));
            fixture.Checkpoint(db).Should().Be("truncated");
            // Hand the tenure over: the writable engine closes, which is where an empty log is deleted.
            SharedOneFilePublicationFixture.Quiet(engine.MappedReaderTable);
            fixture.LogLength.Should().Be(fixture.EmptyLength, "another process is attached: the name stays");
            settings.SharedLogIsEmpty().Should().BeTrue();
            (await SharedOneFileTruncateFixture.Ask(peer, "log", "log:")).Should().Be("empty");
            (await SharedOneFileTruncateFixture.Ask(peer, "read", "value:")).Should().Be("3");
            Verify(db, 3);
            peer.Send("exit");
            await peer.Finish();
            engine.Dispose();
            File.Exists(fixture.Log).Should().BeFalse("the last process to leave removes the empty log");
            settings.SharedLogIsEmpty().Should().BeTrue();
            using var cold = new LiteDatabase(new LiteEngine(fixture.Files.Settings));
            Verify(cold, 3);
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Drain_itself_requires_sole_access_next_to_an_attached_process(string password)
        {
            // A drain empties the WAL for a format conversion. Its caller takes the exclusive lease
            // first, so the drain's own requirement is never the one that refuses; ask it directly.
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            engine.PinIdleLimit = TimeSpan.FromMinutes(10);
            engine.PinHoldLimit = TimeSpan.FromMinutes(10);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var peer = await fixture.Child();
            db.GetCollection("docs").Update(Row(1, 2));
            var core = SharedOneFilePublicationFixture.Core(engine);
            core.Should().NotBeNull("the writer keeps its engine and its tenure between operations");
            var wal = SharedOneFilePublicationFixture.Field<WalIndexService>(core, "_walIndex");
            lock (fixture.Outcomes) fixture.Outcomes.Clear();
            wal.TryDrain().Should().BeFalse("another process is attached: a drain is not the checkpoint's truncation");
            lock (fixture.Outcomes) fixture.Outcomes.Should().Equal("refused:gate");
            fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength);
            Verify(db, 2);
            peer.Send("exit");
            await peer.Finish();
            // Alone, the same request succeeds. The tenure that ran the refused drain is not
            // guaranteed to outlast the peer's exit: any pressure the holder observes meanwhile
            // hands it over and closes that core (seen on Windows x64 and Linux ARM64 CI). A write
            // puts the writer back in tenure with WAL content to drain; with no other process
            // attached, no peer's pressure can end that tenure before the drain below.
            db.GetCollection("docs").Update(Row(1, 3));
            core = SharedOneFilePublicationFixture.Core(engine);
            core.Should().NotBeNull("the writer keeps its engine and its tenure between operations");
            wal = SharedOneFilePublicationFixture.Field<WalIndexService>(core, "_walIndex");
            fixture.LogLength.Should().BeGreaterThan(fixture.EmptyLength);
            lock (fixture.Outcomes) fixture.Outcomes.Clear();
            wal.TryDrain().Should().BeTrue("alone, the drain empties the WAL");
            lock (fixture.Outcomes) fixture.Outcomes.Should().Equal("truncated");
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            Verify(db, 3);
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Legacy_WAL_conversion_stays_sole_next_to_an_attached_process(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var files = fixture.Files;
            using (var data = ChecksumTestFiles.Copy(MappedPlatformTestNative.ReadAllBytes(files.Filename)))
            using (var log = new MemoryStream())
            {
                ChecksumTestFiles.MakeLegacy(data, log, password);
                File.WriteAllBytes(files.Filename, data.ToArray());
            }
            var before = MappedPlatformTestNative.ReadAllBytes(files.Filename);
            using (var peer = new MvccProcess("one-file-maintenance-legacy-reader", files.Filename, password, truncateWithPeers: true))
            {
                await peer.Expect("ready");
                Action open = () => { using var engine = new SharedEngine(fixture.Settings()); };
                open.Should().Throw<LiteException>().WithMessage("*Another process has it open in Shared mode*");
                MappedPlatformTestNative.ReadAllBytes(files.Filename).Should().Equal(before);
                await peer.Finish(release: true);
            }
            using var sole = new SharedEngine(fixture.Settings());
            using var db = new LiteDatabase(sole, disposeOnClose: false);
            Verify(db, 0);
        }
    }
}
#endif
