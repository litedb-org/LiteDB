#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using static LiteDB.Internals.SharedOneFileDisposeCompletion_Tests;
using static LiteDB.Internals.SharedOneFileNotReadyOpen_Tests;

namespace LiteDB.Internals
{
    /// <summary>
    /// The last Dispose waits for the final close (wip-f-p3-dispose), and the final close returns
    /// the slot and DMS before it releases bootstrap (wip-f-not-ready). Together: once the last
    /// Dispose returned, the map is retired, DMS and bootstrap are free, and the next opener is
    /// the sole participant at once, without sharing DMS or waiting out a retiring map.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileDisposeReopen_Tests
    {
        private static readonly TimeSpan Held = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);

        // Null when the map is retired and neither DMS nor bootstrap is held; otherwise what is left.
        private static string Leftover(SharedOneFilePublicationFixture files)
        {
            if (Control(files) != 0) return "map not retired (Control=" + Control(files) + ")";
            // DMS lives on the authority's file (-shm), not on the database file.
            using (var locks = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename)))
                if (!locks.TryExclusiveDms()) return "DMS still held";
            // Another thread: a named mutex held by any thread of this process refuses it.
            var bootstrapFree = Task.Run(() =>
            {
                using var bootstrap = SharedMutexFactory.Create(SharedMutexNameFactory.CreateUsingSha1(
                    SharedMemoryAuthority.PathFor(files.Filename)) + ".Bootstrap");
                bool held;
                try { held = bootstrap.WaitOne(0); }
                catch (AbandonedMutexException) { held = true; }
                if (held) bootstrap.ReleaseMutex();
                return held;
            }).GetAwaiter().GetResult();
            return bootstrapFree ? null : "bootstrap still held";
        }

        [OneFileFact]
        public void Last_dispose_returns_with_the_map_retired_and_the_next_opener_sole_at_once()
        {
            using var files = new SharedOneFilePublicationFixture();
            var sibling = new SharedEngine(files.Settings);
            var writer = new SharedEngine(files.Settings);
            string early = null;
            using (var hold = new ReleasingHold())
            {
                // The writer's tenure ended for the sibling; its holder stops before its reference release.
                EndWriterTenure(writer, sibling, hold);
                sibling.Dispose();
                var disposing = Task.Run(() => writer.Dispose());
                if (disposing.Wait(Held)) early = Leftover(files) ?? "nothing left";
                hold.Resume.Set();
                disposing.Wait(Long).Should().BeTrue();
                disposing.GetAwaiter().GetResult();
            }
            early.Should().BeNull("the last Dispose must not return while its tenure still releases");
            Leftover(files).Should().BeNull("Dispose returned, so the final close retired the map and let go of DMS and bootstrap");
            // Positive control: the probe observes a DMS holder on the authority's file.
            using (var holder = new SharedRangeLocks(SharedMemoryAuthority.PathFor(files.Filename)))
            {
                holder.ShareDms(Long);
                Leftover(files).Should().Be("DMS still held", "the probe must see the authority's real DMS lock");
            }
            Leftover(files).Should().BeNull();

            var stages = new ConcurrentQueue<string>();
            using (var engine = OpenWithStages(files, stages, _ => { }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
                db.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(1);
            stages.Should().Contain("bootstrap-wait").And.NotContain("dms-share-wait").And.NotContain("not-ready-wait");
        }
    }
}
#endif
