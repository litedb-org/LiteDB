#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// What an empty WAL file is for one-file Shared, who may remove its name, and which slots
    /// of the coordination file a lease scan has to probe.
    /// </summary>
    public class SharedOneFileEmptyLog_Tests
    {
        private static BsonDocument Row(int id, int value) => SharedOneFileTruncateFixture.Row(id, value);
        private static void Verify(LiteDatabase db, int first) => SharedOneFileTruncateFixture.Verify(db, first);

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Empty_means_logical_length_zero_for_plain_and_encrypted_logs(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var settings = fixture.Settings();
            settings.SharedLogIsEmpty().Should().BeTrue("no log file exists after the seed's close");
            File.Exists(fixture.Log).Should().BeFalse();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 3));
            settings.SharedLogIsEmpty().Should().BeFalse();
            fixture.Checkpoint(db).Should().Be("truncated");
            // The retained writable engine keeps the emptied file: an encrypted one keeps its preamble page.
            fixture.LogLength.Should().Be(fixture.EmptyLength);
            settings.SharedLogIsEmpty().Should().BeTrue();
            if (password != null)
            {
                // A file shorter than the preamble is an interrupted creation: it holds nothing either.
                var other = Path.Combine(Path.GetDirectoryName(fixture.Filename), "short.db");
                File.WriteAllBytes(FileHelper.GetLogFile(other), new byte[] { 1, 2, 3 });
                var shortLog = fixture.Settings();
                shortLog.Filename = other;
                Action read = () => shortLog.SharedLogIsEmpty();
                read.Should().NotThrow();
            }
            Verify(db, 3);
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Emptied_log_stays_next_to_a_process_that_attached_and_goes_with_the_last_one(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var settings = fixture.Settings();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 3));
            fixture.Checkpoint(db).Should().Be("truncated");
            var peer = await fixture.Child();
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
            using var cold = new LiteDatabase(new LiteEngine(fixture.Files.Settings));
            Verify(cold, 3);
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Switched_off_a_handoff_deletes_the_emptied_log_next_to_an_attached_process(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open(on: false);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 3));
            fixture.Checkpoint(db).Should().Be("truncated");
            var peer = await fixture.Child(on: false);
            SharedOneFilePublicationFixture.Quiet(engine.MappedReaderTable);
            File.Exists(fixture.Log).Should().BeFalse("today's rule: every close of a writable engine deletes an empty log");
            (await SharedOneFileTruncateFixture.Ask(peer, "read", "value:")).Should().Be("3");
            peer.Send("exit");
            await peer.Finish();
            Verify(db, 3);
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Sole_participant_still_deletes_its_emptied_log_at_handoff(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 3));
            fixture.Checkpoint(db).Should().Be("truncated");
            SharedOneFilePublicationFixture.Quiet(engine.MappedReaderTable);
            File.Exists(fixture.Log).Should().BeFalse("nobody else is attached: the close deletes as before");
            Verify(db, 3);
            db.GetCollection("docs").Update(Row(1, 4));
            Verify(db, 4);
        }


        [OneFileFact]
        public void Scan_skips_a_slot_without_a_ready_block_only_when_asked_to()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var authority = engine.MappedReaderTable.Authority;
            SharedOneFilePublicationFixture.Quiet(engine.MappedReaderTable);
            using (var reader = engine.Query("docs", new Query()))
            {
                reader.Read().Should().BeTrue();
                SharedMemoryReaderTable.Scan(authority, skipFree: true).Should().Equal(SharedMemoryReaderTable.Scan(authority))
                    .And.HaveCount(1, "a ready slot is probed and read either way");
            }
            // A process that has the slot's liveness lock but not yet a ready block: being claimed.
            using var claimer = new SharedRangeLocks(SharedMemoryAuthority.PathFor(fixture.Filename));
            claimer.TryClaim(authority.Slot + 3).Should().BeTrue();
            SharedMemoryReaderTable.Scan(authority).Should().BeNull("the full scan refuses a live slot it cannot read");
            SharedMemoryReaderTable.Scan(authority, skipFree: true).Should().BeEmpty("a blank slot publishes no generation, whoever holds its lock");
            // The writer's own scan is the one that skips: a process that is attaching does not
            // make a checkpoint give up.
            engine.MappedReaderTable.LiveVersions().Should().BeEmpty();
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 1));
            fixture.Checkpoint(db).Should().Be("truncated");
            // End the tenure so the map is quiet for the direct scans below.
            var pin = engine.Pin;
            if (pin != null) { pin.RequestRelease(force: false); pin.WaitReleased(); }
            // The same live slot with a generation word but no ready block is damage, not a free
            // slot: nothing may be concluded from it, with either scan.
            var word = SharedMemoryLayout.Blocks + (long)(authority.Slot + 3) * authority.Header.Stride +
                SharedMemoryLayout.ReaderOffset + 8L * (authority.Header.Generations - 1);
            authority.Map.Store(word, unchecked((long)(((ulong)(uint)~7 << 32) | 7u)));
            SharedMemoryReaderTable.Scan(authority, skipFree: true).Should().BeNull("a generation without a ready block is never read as 'no reader'");
            authority.Map.Store(word, 0);
            SharedMemoryReaderTable.Scan(authority, skipFree: true).Should().BeEmpty();
            claimer.ReleaseSlot(authority.Slot + 3);
            // Without the lock the same damage belongs to a dead process and is ignored, as before.
            authority.Map.Store(word, unchecked((long)(((ulong)(uint)~7 << 32) | 7u)));
            SharedMemoryReaderTable.Scan(authority, skipFree: true).Should().BeEmpty();
            authority.Map.Store(word, 0);
        }
    }
}
#endif
