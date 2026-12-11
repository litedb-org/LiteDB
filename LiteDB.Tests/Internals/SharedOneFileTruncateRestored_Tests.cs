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
    /// The tests that attacked a remote truncation next to this attached process before commit
    /// 40e6ae27e required exclusive DMS for it, in their earlier form, with truncation next to
    /// attached processes switched on. The rule they attack is the one that is back.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileTruncateRestored_Tests
    {
        private static BsonDocument Row(int id, int value) => SharedOneFilePublicationFixture.Row(id, value);
        private static void Verify(LiteDatabase db, int first) => SharedOneFilePublicationFixture.Verify(db, first);
        private static MvccProcess Writer(SharedOneFileTruncateFixture fixture) =>
            new MvccProcess("one-file-warm-writer", fixture.Filename, fixture.Password, truncateWithPeers: true);

        [OneFileTheory]
        [InlineData(null, false)] [InlineData(null, true)]
        [InlineData("secret", false)] [InlineData("secret", true)]
        public void Repeated_remote_full_WAL_reset_does_not_reuse_a_stale_cached_read_version(string password, bool legacy)
        {
            using var fixture = new SharedOneFileTruncateFixture(password, legacy);
            var engine = fixture.Open();
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var remote = Writer(fixture))
            {
                remote.Expect("ready").GetAwaiter().GetResult();
                engine.Update("docs", new[] { Row(1, 0) });
                long? repeatedVersion = null;
                for (var value = 1; value <= 4; value++)
                {
                    engine.CoordinatedIdleLimit = TimeSpan.FromMinutes(1);
                    SpinWait.SpinUntil(() =>
                    {
                        db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, value - 1));
                        return engine.HasCachedSnapshot;
                    }, TimeSpan.FromSeconds(5)).Should().BeTrue("a stable pre-reset cache must actually be installed");
                    var cached = engine.MappedReaderTable.ReadCache.Snapshot;
                    if (value > 2) cached.Status.Version.Should().Be(repeatedVersion.Value,
                        "full WAL reset/reuse must actually collide with the previous cached read version");
                    repeatedVersion = cached.Status.Version;
                    remote.Send("reset " + value); remote.Expect("reset-done").GetAwaiter().GetResult();
                    Verify(db, value);
                    engine.Update("docs", new[] { Row(1, value) }).Should().Be(1);
                    engine.MappedReaderTable.ReadCache.Snapshot.Should().NotBeSameAs(cached);
                }
                remote.Send("exit"); remote.Finish().GetAwaiter().GetResult();
            }
            engine.Dispose();
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var cold = new LiteDatabase(new LiteEngine(fixture.Files.Settings)); Verify(cold, 4);
            }
        }

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("secret")]
        public async Task Cache_installed_at_version_zero_is_not_reused_after_the_next_truncation(string password)
        {
            using var fixture = new SharedOneFileTruncateFixture(password);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var writer = await fixture.Child();
            (await SharedOneFileTruncateFixture.Ask(writer, "pragma 0", "pragma-set")).Should().BeEmpty();
            for (var value = 1; value <= 3; value++)
            {
                (await SharedOneFileTruncateFixture.Ask(writer, "commit " + value, "committed")).Should().BeEmpty();
                (await SharedOneFileTruncateFixture.Ask(writer, "checkpoint", "checkpointed:")).Should().Be("truncated");
                // Every cache of this loop is installed on an empty WAL: the same version, 0, each time.
                SpinWait.SpinUntil(() =>
                {
                    db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, value));
                    return engine.HasCachedSnapshot;
                }, TimeSpan.FromSeconds(5)).Should().BeTrue();
                engine.MappedReaderTable.ReadCache.Snapshot.Status.Version.Should().Be(0);
                Verify(db, value);
            }
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Reclaimed_WAL_address_negative_control_requires_the_post_record_fence(bool skipRecheck)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var writer = Writer(fixture);
            writer.Expect("ready").GetAwaiter().GetResult();
            writer.Send("commit");
            writer.Expect("committed").GetAwaiter().GetResult();
            // Cache a distant page, leaving the target's WAL address unread.
            for (var i = 0; i < 3; i++) db.GetCollection("docs").FindById(160);
            engine.HasCachedSnapshot.Should().BeTrue();
            engine.UnsafeSkipCoordinationRecheck = skipRecheck;
            var reached = 0;
            engine.CoordinationStage = stage =>
            {
                if (stage != "cached-status") return;
                engine.CoordinationStage = null;
                reached++;
                // The other process empties the WAL between this reader's status read and its lease.
                writer.Send("checkpoint");
                writer.Expect("checkpointed").GetAwaiter().GetResult();
                fixture.LogLength.Should().Be(0, "the remote checkpoint truncated next to this attached reader");
            };
            Action read = () => db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, 1));
            if (skipRecheck) read.Should().Throw<Exception>("the negative control reads a removed WAL position");
            else read.Should().NotThrow();
            reached.Should().Be(1);
            writer.Send("exit");
            writer.Finish().GetAwaiter().GetResult();
        }

        [OneFileFact]
        public async Task Collected_warm_result_allows_remote_drain_next_to_this_attached_process()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var writer = Writer(fixture);
            await writer.Expect("ready");
            SharedOneFileWarmReads_Tests.Warm(engine, db);
            var table = engine.MappedReaderTable;
            var weak = SharedOneFileWarmLifetime_Tests.Abandon(engine);
            SharedOneFileWarmLifetime_Tests.Collect();
            weak.IsAlive.Should().BeFalse();
            SpinWait.SpinUntil(() => !table.HasReaders, TimeSpan.FromSeconds(5)).Should().BeTrue();
            writer.Send("commit");
            await writer.Expect("committed");
            writer.Send("checkpoint");
            await writer.Expect("checkpointed");
            (File.Exists(fixture.Log) ? new FileInfo(fixture.Log).Length : 0).Should().Be(0);
            writer.Send("exit");
            await writer.Finish();
            Verify(db, 1);
        }

        [OneFileFact]
        public async Task Collected_warm_stream_does_not_block_a_remote_writers_WAL_drain_next_to_this_process()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var writer = Writer(fixture);
            await writer.Expect("ready");
            SharedOneFileWarmReads_Tests.Warm(engine, db);
            var cache = engine.MappedReaderTable.ReadCache;
            var snapshot = cache.Snapshot;
            var abandoned = SharedOneFileWarmReview_Tests.AbandonWarmStream(engine);
            for (var pass = 0; pass < 3; pass++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            try
            {
                abandoned.IsAlive.Should().BeFalse();
                await SharedOneFileWarmReview_Tests.AwaitCleanup(() => !engine.MappedReaderTable.HasReaders,
                    "the collected warm stream must release its generation before the remote commit");
                writer.Send("commit");
                await writer.Expect("committed");
                writer.Send("checkpoint");
                await writer.Expect("checkpointed");
                (File.Exists(fixture.Log) ? new FileInfo(fixture.Log).Length : 0).Should().Be(0,
                    "the only streamed reader was collected before the remote commit and checkpoint");
            }
            finally
            {
                writer.Send("exit");
                await writer.Finish();
                lock (cache.Gate)
                {
                    snapshot.Readers = 0;
                    snapshot.Lease?.Dispose();
                    snapshot.Lease = null;
                    cache.Dispose();
                }
            }
            Verify(db, 1);
        }

        [OneFileFact]
        public async Task Reset_interrupted_next_to_this_attached_process_keeps_storage_and_repairs_the_same_authority()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var table = engine.MappedReaderTable;
            var identity = table.Authority.Header.Authority;
            var epoch = table.Authority.Map.Load(SharedMemoryLayout.ResetEpoch);
            // The child dies while it publishes version 0 after emptying the WAL, with this
            // process attached: it holds main, WRITE and the bootstrap mutex at that point.
            using (var child = new MvccProcess("one-file-mutation-cut", fixture.Filename, null, "version-reset", truncateWithPeers: true))
            {
                await child.Expect("ready");
                await child.Kill(sharedFilesRemainOpen: true);
            }
            table.Authority.Map.Load(SharedMemoryLayout.ResetEpoch).Should().BeGreaterThan(epoch);
            table.Authority.Header.Authority.Should().Be(identity);
            for (var repeat = 0; repeat < 2; repeat++)
            {
                Verify(db, 1);
                db.Checkpoint();
                SharedOneFilePublicationFixture.Quiet(table);
            }
        }
    }
}
#endif
