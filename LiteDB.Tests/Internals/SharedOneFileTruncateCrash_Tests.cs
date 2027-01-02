#if NET8_0_OR_GREATER
using System;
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
    /// The truncating writer dies, or a process attaches, at each step of a truncation that
    /// runs next to attached processes. The survivors hold no durable state: whoever next owns
    /// the main mutex recovers the files exactly as after a truncation with nobody attached.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileTruncateCrash_Tests
    {
        private static BsonDocument Row(int id, int value) => SharedOneFileTruncateFixture.Row(id, value);
        private static void Verify(LiteDatabase db, int first) => SharedOneFileTruncateFixture.Verify(db, first);
        private static Task<string> Ask(MvccProcess child, string command, string prefix) =>
            SharedOneFileTruncateFixture.Ask(child, command, prefix);

        private static async Task Cut(MvccProcess writer, string command)
        {
            writer.Send(command);
            (await writer.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("cut", "the writer reaches its stage inside '" + command + "'");
        }

        [OneFileTheory]
        // Every durable and published step of the truncation: backfill done and synced, salt
        // rotated, log emptied, version 0 and the reset epoch stored, fence closed.
        [InlineData("before-reset-lease", null, false)]
        [InlineData("before-reclaim", null, false)] [InlineData("before-reclaim", null, true)]
        [InlineData("checkpoint-before-clear", null, false)] [InlineData("checkpoint-before-clear", "secret", true)]
        [InlineData("checkpoint-after-clear", null, false)] [InlineData("checkpoint-after-clear", "secret", true)]
        [InlineData("after-reclaim", null, false)] [InlineData("after-reclaim", null, true)]
        [InlineData("version-reset", null, false)] [InlineData("version-reset", "secret", true)]
        [InlineData("structural-end", null, false)] [InlineData("structural-end", null, true)]
        public async Task Writer_killed_at_each_truncation_step_leaves_attached_processes_a_complete_database(string stage, string password, bool reading)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child(stage);
            (await Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            (await Ask(writer, "commit 5", "committed")).Should().BeEmpty();
            // An idle attached process, or one that read and holds a cached snapshot of the WAL.
            if (reading)
            {
                for (var i = 0; i < 3; i++) db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, 5));
                engine.HasCachedSnapshot.Should().BeTrue();
            }
            await Cut(writer, "checkpoint");
            await writer.Kill(sharedFilesRemainOpen: true);

            // This process recovers: it takes the abandoned main mutex at its next protected read.
            for (var repeat = 0; repeat < 2; repeat++) Verify(db, 5);
            // A third process attaches to the recovered files and can itself write and truncate.
            var third = await fixture.Child();
            (await Ask(third, "read", "value:")).Should().Be("5");
            (await Ask(third, "commit 6", "committed")).Should().BeEmpty();
            (await Ask(third, "checkpoint", "checkpointed:")).Should().Be("truncated");
            Verify(db, 6);
            third.Send("exit");
            await third.Finish();
            engine.Dispose();
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var cold = new LiteDatabase(new LiteEngine(fixture.Files.Settings));
                Verify(cold, 6);
            }
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Process_attaches_while_a_checkpoint_validates_and_backfills(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child("before-reset-lease");
            (await Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            (await Ask(writer, "commit 5", "committed")).Should().BeEmpty();
            SharedOneFileTruncateFixture.Attached(engine.MappedReaderTable).Should().Be(2);
            await Cut(writer, "checkpoint");
            // Validation, backfill and both syncs are done; the writer holds main but not bootstrap.
            var attacher = fixture.Start();
            SpinWait.SpinUntil(() => SharedOneFileTruncateFixture.Attached(engine.MappedReaderTable) == 3, TimeSpan.FromSeconds(10))
                .Should().BeTrue("a process claims its slot under the bootstrap mutex while the checkpoint is in its long part");
            // It still holds that mutex for a moment after the claim, and the reset would not wait for it.
            using (var bootstrap = fixture.Bootstrap())
            {
                bootstrap.WaitOne(TimeSpan.FromSeconds(10)).Should().BeTrue("the attacher waits for main without the bootstrap mutex");
                bootstrap.ReleaseMutex();
            }
            writer.Send("continue");
            (await writer.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("checkpointed:truncated");
            await attacher.Expect("ready");
            (await Ask(attacher, "read", "value:")).Should().Be("5");
            Verify(db, 5);
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Process_attaching_during_the_reset_waits_for_it_or_takes_over_from_a_killed_writer(bool kill)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child("before-reclaim");
            (await Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            (await Ask(writer, "commit 5", "committed")).Should().BeEmpty();
            await Cut(writer, "checkpoint");
            // The writer holds the bootstrap mutex: salt rotation and SetLength(0) are next.
            var attacher = fixture.Start();
            var ready = attacher.ReadLine(TimeSpan.FromSeconds(30));
            ready.Wait(TimeSpan.FromMilliseconds(500)).Should().BeFalse("nobody attaches while the WAL is emptied");
            SharedOneFileTruncateFixture.Attached(engine.MappedReaderTable).Should().Be(2, "the attacher has not claimed a slot");
            if (kill) await writer.Kill(sharedFilesRemainOpen: true);
            else
            {
                writer.Send("continue");
                (await writer.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("checkpointed:truncated");
            }
            // Killed: the attacher inherits the abandoned bootstrap mutex, then the abandoned main
            // mutex, and recovers the half-finished checkpoint before it reads.
            (await ready).Should().Be("ready");
            (await Ask(attacher, "read", "value:")).Should().Be("5");
            Verify(db, 5);
            (await Ask(attacher, "commit 6", "committed")).Should().BeEmpty();
            (await Ask(attacher, "checkpoint", "checkpointed:")).Should().Be("truncated");
            Verify(db, 6);
        }

        [OneFileTheory]
        // The attacher holds: the bootstrap mutex; bootstrap, shared DMS and its slot; shared
        // DMS and its slot while it waits to validate storage.
        [InlineData("created", null)]
        [InlineData("claimed", null)]
        [InlineData("before-storage", null)] [InlineData("before-storage", "secret")]
        public async Task Close_never_deletes_the_emptied_log_under_a_process_that_is_attaching(string stage, string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var settings = fixture.Settings();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Update(Row(1, 3));
            fixture.Checkpoint(db).Should().Be("truncated");
            var attacher = fixture.Start("attach:" + stage);
            (await attacher.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("cut");
            // End the tenure: the writable engine closes while the other process is mid-attach.
            // At before-storage the attacher's own request has already asked for it, and a
            // handoff request of this test would queue behind that one.
            var pin = engine.Pin;
            if (pin != null)
            {
                pin.RequestRelease(force: false);
                pin.WaitReleased();
            }
            SpinWait.SpinUntil(() => engine.Pin == null, TimeSpan.FromSeconds(5)).Should().BeTrue("the tenure ended and its engine closed");
            fixture.LogLength.Should().Be(fixture.EmptyLength, "a process that is attaching keeps the log's name");
            attacher.Send("continue");
            await attacher.Expect("ready");
            (await Ask(attacher, "log", "log:")).Should().Be("empty");
            (await Ask(attacher, "read", "value:")).Should().Be("3");
            (await Ask(attacher, "commit 4", "committed")).Should().BeEmpty();
            Verify(db, 4);
            settings.SharedLogIsEmpty().Should().BeFalse();
        }
    }
}
#endif
