#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    [Collection("SharedOneFilePublication")]
    public class SharedWriterTenureCoherenceBreadth_Tests
    {
        [OneFileTheory]
        [InlineData(null, false)] [InlineData(null, true)]
        [InlineData("secret", false)] [InlineData("secret", true)]
        public void Remote_metadata_replacement_invalidates_retained_core_and_preserves_old_snapshot(string password, bool legacy)
        {
            using var files = new SharedOneFilePublicationFixture(password, legacy);
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                engine.Update("docs", new[] { Row(1, 0) });
                SharedOneFileWarmReads_Tests.Warm(engine, db);
                using var old = engine.Query("docs", new Query());
                old.Read().Should().BeTrue();
                var core = Core(engine);
                using var remote = new MvccProcess("one-file-warm-writer", files.Filename, password);
                remote.Expect("ready").GetAwaiter().GetResult();
                remote.Send("metadata"); remote.Expect("metadata-done").GetAwaiter().GetResult();
                db.GetCollection("docs").Find(Query.EQ("value", 3)).Should().BeEquivalentTo(Enumerable.Range(1, 3).Select(id => Row(id, 3)));
                db.GetCollection("archive").Find(Query.EQ("$.value + 10", 10)).Should().BeEquivalentTo(Enumerable.Range(1, 160).Select(id => Row(id, 0)));
                db.GetCollectionNames().Should().BeEquivalentTo(new[] { "docs", "archive", "sentinel" });
                engine.Update("docs", new[] { Row(1, 4) }).Should().Be(1);
                Core(engine).Should().NotBeSameAs(core);
                new[] { old.Current.AsDocument }.Concat(Rows(old)).Should().BeEquivalentTo(Enumerable.Range(1, 160).Select(id => Row(id, 0)));
                remote.Send("exit"); remote.Finish().GetAwaiter().GetResult();
            }
            using var cold = new LiteDatabase(new LiteDB.Engine.LiteEngine(files.Settings));
            cold.GetCollection("docs").FindAll().Should().BeEquivalentTo(Enumerable.Range(1, 3).Select(id => Row(id, id == 1 ? 4 : 3)));
            cold.GetCollection("docs").Find(Query.EQ("value", 4)).Should().BeEquivalentTo(new[] { Row(1, 4) });
            cold.GetCollection("archive").Find(Query.EQ("$.value + 10", 10)).Should().BeEquivalentTo(Enumerable.Range(1, 160).Select(id => Row(id, 0)));
            cold.GetCollection("sentinel").Find(Query.EQ("value", 9)).Should().BeEquivalentTo(new[] { Row(42, 9) });
        }

        [OneFileTheory]
        [InlineData(null, false)] [InlineData(null, true)]
        [InlineData("secret", false)] [InlineData("secret", true)]
        public void Repeated_remote_full_WAL_reset_does_not_reuse_a_stale_cached_read_version(string password, bool legacy)
        {
            using var files = new SharedOneFilePublicationFixture(password, legacy);
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            // Independent writer facade shares the sole process DMS participant.
            // A second process must retain the WAL, covered by the test below.
            using (var writer = new SharedEngine(files.Settings))
            using (var writerDb = new LiteDatabase(writer, disposeOnClose: false))
            {
                engine.Update("docs", new[] { Row(1, 0) });
                long? repeatedVersion = null;
                for (var value = 1; value <= 4; value++)
                {
                    engine.CoordinatedIdleLimit = TimeSpan.FromMinutes(1);
                    System.Threading.SpinWait.SpinUntil(() =>
                    {
                        db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, value - 1));
                        return engine.HasCachedSnapshot;
                    }, TimeSpan.FromSeconds(5)).Should().BeTrue("a stable pre-reset cache must actually be installed");
                    var cached = engine.MappedReaderTable.ReadCache.Snapshot;
                    if (value > 2) cached.Status.Version.Should().Be(repeatedVersion.Value,
                        "full WAL reset/reuse must actually collide with the previous cached read version");
                    repeatedVersion = cached.Status.Version;
                    writerDb.GetCollection("docs").Update(Row(1, value));
                    writerDb.Checkpoint();
                    new System.IO.FileInfo(files.Log).Length.Should().Be(password == null ? 0 : Constants.PAGE_SIZE);
                    Verify(db, value);
                    engine.Update("docs", new[] { Row(1, value) }).Should().Be(1);
                    engine.MappedReaderTable.ReadCache.Snapshot.Should().NotBeSameAs(cached);
                }
            }
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var cold = new LiteDatabase(new LiteDB.Engine.LiteEngine(files.Settings)); Verify(cold, 4);
            }
        }

        [OneFileTheory]
        [InlineData(null, false)] [InlineData(null, true)]
        [InlineData("secret", false)] [InlineData("secret", true)]
        public void Repeated_remote_partial_checkpoint_preserves_the_WAL_and_invalidates_stale_cache(string password, bool legacy)
        {
            using var files = new SharedOneFilePublicationFixture(password, legacy);
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var remote = new MvccProcess("one-file-warm-writer", files.Filename, password))
            {
                remote.Expect("ready").GetAwaiter().GetResult();
                engine.Update("docs", new[] { Row(1, 0) });
                // A third process holds a reader lease throughout: that, and nothing else, keeps
                // every remote checkpoint of this test partial ("backfill" fails if the WAL is emptied).
                using var holder = LeaseHolder(files, password);
                long previousVersion = -1;
                for (var value = 1; value <= 4; value++)
                {
                    engine.CoordinatedIdleLimit = TimeSpan.FromMinutes(1);
                    System.Threading.SpinWait.SpinUntil(() =>
                    {
                        db.GetCollection("docs").FindById(1).As<object>().Should().BeEquivalentTo(Row(1, value - 1));
                        return engine.HasCachedSnapshot;
                    }, TimeSpan.FromSeconds(5)).Should().BeTrue("a stable pre-reset cache must actually be installed");
                    var cached = engine.MappedReaderTable.ReadCache.Snapshot;
                    cached.Status.Version.Should().BeGreaterThan(previousVersion);
                    previousVersion = cached.Status.Version;
                    remote.Send("backfill " + value); remote.Expect("backfill-done").GetAwaiter().GetResult();
                    Verify(db, value);
                    engine.Update("docs", new[] { Row(1, value) }).Should().Be(1);
                    engine.MappedReaderTable.ReadCache.Snapshot.Should().NotBeSameAs(cached);
                }
                Release(holder);
                remote.Send("exit"); remote.Finish().GetAwaiter().GetResult();
            }
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var cold = new LiteDatabase(new LiteDB.Engine.LiteEngine(files.Settings)); Verify(cold, 4);
            }
        }

        // The reader lease of another process: its snapshot is the seed, 160 rows of value 0.
        private static MvccProcess LeaseHolder(SharedOneFilePublicationFixture files, string password)
        {
            var holder = new MvccProcess("one-file-truncate", files.Filename, password);
            holder.Expect("ready").GetAwaiter().GetResult();
            holder.Send("hold"); holder.Expect("holding:0").GetAwaiter().GetResult();
            return holder;
        }

        private static void Release(MvccProcess holder)
        {
            holder.Send("release"); holder.Expect("released:160").GetAwaiter().GetResult();
            holder.Send("exit"); holder.Finish().GetAwaiter().GetResult();
        }

        [OneFileTheory]
        [InlineData(null, false)] [InlineData(null, true)]
        [InlineData("secret", false)] [InlineData("secret", true)]
        public void Tenure_release_between_cached_pin_check_and_use_observes_remote_partial_checkpoint(string password, bool legacy) =>
            TenureReleaseObservesRemoteCheckpoint(password, legacy, truncate: false);

        [OneFileTheory]
        [InlineData(null, false)] [InlineData("secret", true)]
        public void Tenure_release_between_cached_pin_check_and_use_observes_remote_truncation(string password, bool legacy) =>
            TenureReleaseObservesRemoteCheckpoint(password, legacy, truncate: true);

        // The remote checkpoint is partial (a third process holds a lease) or empties the WAL.
        private static void TenureReleaseObservesRemoteCheckpoint(string password, bool legacy, bool truncate)
        {
            using var files = new SharedOneFilePublicationFixture(password, legacy);
            using (var engine = new SharedEngine(files.Settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            using (var remote = new MvccProcess("one-file-warm-writer", files.Filename, password))
            {
                remote.Expect("ready").GetAwaiter().GetResult();
                using var holder = truncate ? null : LeaseHolder(files, password);
                var reached = 0;
                for (var value = 1; value <= 4; value++)
                {
                    using var closing = new ManualResetEventSlim();
                    using var finishClose = new ManualResetEventSlim();
                    engine.OwnershipStage = stage =>
                    {
                        if (stage != "before-tenure-close") return;
                        closing.Set();
                        finishClose.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    };
                    try
                    {
                        engine.Update("docs", new[] { Row(1, value - 1) }).Should().Be(1);
                        var pin = engine.Pin;
                        pin.Should().NotBeNull();
                        pin.RequestRelease(force: false);
                        closing.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                        engine.CoordinationStage = stage =>
                        {
                            if (stage != "cached-pin") return;
                            engine.CoordinationStage = null;
                            reached++;
                            // The real holder clears the volatile pin between
                            // the reader's null check and use of that pin.
                            finishClose.Set();
                            pin.WaitReleased();
                            engine.Pin.Should().BeNull();
                            // Each command fails in the child unless the checkpoint had that outcome.
                            remote.Send((truncate ? "reset " : "backfill ") + value);
                            remote.Expect(truncate ? "reset-done" : "backfill-done").GetAwaiter().GetResult();
                        };
                        Verify(db, value);
                    }
                    finally
                    {
                        finishClose.Set();
                        engine.CoordinationStage = null;
                        engine.OwnershipStage = null;
                    }
                }
                reached.Should().Be(4, "every iteration must force the checked pin to detach before use");
                if (holder != null) Release(holder);
                remote.Send("exit"); remote.Finish().GetAwaiter().GetResult();
            }
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var cold = new LiteDatabase(new LiteDB.Engine.LiteEngine(files.Settings)); Verify(cold, 4);
            }
        }

        private static IEnumerable<BsonDocument> Rows(IBsonDataReader reader)
        {
            while (reader.Read()) yield return reader.Current.AsDocument;
        }
    }
}
#endif
