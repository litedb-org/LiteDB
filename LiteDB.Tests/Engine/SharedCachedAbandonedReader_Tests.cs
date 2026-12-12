#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // #3135 for results served from the connection's cached (warm) snapshot, with nothing
    // in the test keeping the result, its cleanup owner or the snapshot reachable.
    [Collection(nameof(SharedAbandonedReaderCollection))]
    public class SharedCachedAbandonedReader_Tests
    {
        // Warm: cursor on the cached snapshot. Measured: the same behind the writer-pressure
        // wrapper. Retired: a write replaced the cached snapshot, so only the abandoned result
        // still reaches the old snapshot, its engine and its lease.
        public enum Result { Warm, Measured, Retired }

        // Queued: the real reaper. Rejected/Throws: the cleanup dispatch fails until the
        // periodic timer retries it.
        public enum Dispatch { Queued, Rejected, Throws }

        [MappedTheory]
        [InlineData(Result.Warm, Dispatch.Queued)]
        [InlineData(Result.Warm, Dispatch.Rejected)]
        [InlineData(Result.Warm, Dispatch.Throws)]
        [InlineData(Result.Measured, Dispatch.Queued)]
        [InlineData(Result.Measured, Dispatch.Rejected)]
        [InlineData(Result.Measured, Dispatch.Throws)]
        [InlineData(Result.Retired, Dispatch.Queued)]
        [InlineData(Result.Retired, Dispatch.Rejected)]
        [InlineData(Result.Retired, Dispatch.Throws)]
        public void Collected_cached_snapshot_stream_releases_its_reader_count_lease_and_pins(Result kind, Dispatch dispatch)
        {
            using var file = new MappedTestFile();
            SharedAbandonedReader_Tests.Seed(file.Filename);
            var engine = new SharedEngine(new EngineSettings { SharedOneFile = false, Filename = file.Filename }) { CoordinatedIdleLimit = TimeSpan.FromMinutes(1) };
            var writer = new SharedEngine(new EngineSettings { SharedOneFile = false, Filename = file.Filename });
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            SharedReaderCleanup cleanup = null;
            var attempts = 0;
            var retry = 0;
            Func<WaitCallback, object, bool> injector = dispatch == Dispatch.Queued ? null : (callback, state) =>
            {
                Interlocked.Increment(ref attempts);
                if (Volatile.Read(ref retry) != 0) return ThreadPool.UnsafeQueueUserWorkItem(callback, state);
                if (dispatch == Dispatch.Throws) throw new OutOfMemoryException("Injected dispatch failure.");
                return false;
            };
            try
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                using var writerDb = new LiteDatabase(writer, disposeOnClose: false);
                for (var i = 0; i < 4; i++) db.GetCollection("docs").FindById(1)["_id"].AsInt32.Should().Be(1);
                engine.HasCachedSnapshot.Should().BeTrue("the warm path needs an installed cached snapshot; reason={0}", engine.CoordinationFallbackReason);
                var readers = (SharedReaderRegistry)Field(typeof(SharedEngine), "_readers").GetValue(engine);
                readers.LiveVersions().Should().BeEmpty("an idle cached snapshot owns no lease");
                // The snapshot's page cache, held weakly: only the product may keep a retired one alive.
                var pages = CachedPageCache(engine);
                var idlePins = Pins(pages).Value;
                // Waits for a timer drain already running, so no periodic drain can take
                // this test's owner before the injected rejection is observed.
                if (injector != null) PauseTimerDrain(true);

                // Held strongly until the checks below that need the open result: a background
                // GC must not let the reaper release it before the test drops it on purpose.
                var held = Abandon(engine, kind, injector, out var snapshot, out var weak);
                var versions = readers.LiveVersions();
                versions.Should().HaveCount(1, "the streaming result holds the cached snapshot's lease");
                Pins(pages).Should().BeGreaterThan(idlePins, "the open cursor pins pages of the cached snapshot");
                if (kind == Result.Retired)
                {
                    Task.Run(() => writerDb.GetCollection("docs").Update(Row(1, 1)).Should().BeTrue()).GetAwaiter().GetResult();
                    for (var i = 0; i < 3; i++) db.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(1);
                    ReferenceEquals(CachedSnapshot(engine), snapshot.Target).Should().BeFalse("a newer snapshot must replace the abandoned one");
                    readers.LiveVersions().Should().Equal(versions, "only the abandoned result still holds a lease");
                }

                held[0] = null;
                SharedAbandonedReader_Tests.Collect();
                weak.IsAlive.Should().BeFalse();
                if (injector != null)
                {
                    Volatile.Read(ref attempts).Should().Be(0, "finalizers must only publish owners, never dispatch or dispose them");
                    cleanup = Pending(injector);
                    cleanup.Should().NotBeNull("the result's finalizer must have published its cleanup owner");
                    Action drain = SharedReaderCleanup.Drain;
                    drain.Should().NotThrow("queue failures must be contained by the reaper");
                    Volatile.Read(ref attempts).Should().BeGreaterThan(0);
                    RootAllocated(cleanup).Should().BeTrue();
                    readers.LiveVersions().Should().Equal(versions, "a rejected owner must keep its lease until its cursor is disposed");
                    ReaderCount(engine).Should().Be(1);
                    SharedAbandonedReader_Tests.Collect();
                    Volatile.Read(ref finalized).Should().Be(0, "rejection must retain the pinned resource graph");
                    Pins(pages).Should().BeGreaterThan(idlePins, "a rejected owner must keep the cursor's pins until its cursor is disposed");
                    Volatile.Write(ref retry, 1);
                    PauseTimerDrain(false);
                }

                var released = SpinWait.SpinUntil(() => ReaderCount(engine) == 0 && readers.LiveVersions()?.Length == 0 &&
                    (cleanup == null || !RootAllocated(cleanup)), TimeSpan.FromSeconds(5));
                new { released, readers = ReaderCount(engine), leases = readers.LiveVersions()?.Length, finalized = Volatile.Read(ref finalized) }
                    .Should().BeEquivalentTo(new { released = true, readers = 0, leases = 0, finalized = 0 },
                        "an abandoned cached-snapshot stream must release its reader count, its lease and its page pins");
                if (injector != null) Volatile.Read(ref attempts).Should().BeGreaterThan(1);
                // A wrapper the cleanup cannot see through would leave the cursor to its own
                // finalizer, which marks it disposed without releasing its enumerator.
                // A released retired snapshot is closed, and its cache may already be collected.
                if (kind != Result.Retired) Pins(pages).Should().Be(idlePins, "the deferred disposal must release the cursor's pages in the cached snapshot");
                else (Pins(pages) ?? 0).Should().BeLessThanOrEqualTo(idlePins, "the deferred disposal must release the cursor's pages in the retired snapshot");
                SharedAbandonedReader_Tests.Collect();
                Volatile.Read(ref finalized).Should().Be(0);
            }
            finally
            {
                Volatile.Write(ref retry, 1);
                PauseTimerDrain(false);
                try
                {
                    try { writer.Dispose(); }
                    finally { engine.Dispose(); }
                }
                finally
                {
                    SharedAbandonedReader_Tests.Collect();
                    PageBuffer.FinalizedInUse = null;
                }
            }
            Volatile.Read(ref finalized).Should().Be(0, "no page of the abandoned cursor may be finalized while shared");

            var first = kind == Result.Retired ? 1 : 0;
            using (var peer = new LiteDatabase(new ConnectionString { SharedOneFile = false, Filename = file.Filename, Connection = ConnectionType.Shared }))
            {
                Verify(peer, first);
                peer.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "peer" });
                peer.Checkpoint();
            }
            using var reopened = new LiteDatabase(file.Filename);
            Verify(reopened, first);
            reopened.GetCollection("other").FindById(1)["value"].AsString.Should().Be("peer");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object[] Abandon(SharedEngine engine, Result kind, Func<WaitCallback, object, bool> injector,
            out WeakReference snapshot, out WeakReference weak)
        {
            snapshot = new WeakReference(CachedSnapshot(engine));
            var hits = engine.CoordinatedReadHits;
            var measured = engine.MeasuredStreamingReaders;
            engine.ForceCoordinatedYield = kind == Result.Measured;
            IBsonDataReader reader;
            try { reader = engine.Query("docs", new Query()); }
            finally { engine.ForceCoordinatedYield = false; }
            reader.Should().BeOfType<SharedDataReader>("the result must exceed the buffering budget");
            engine.CoordinatedReadHits.Should().Be(hits + 1, "the abandoned stream must come from the cached snapshot");
            engine.MeasuredStreamingReaders.Should().Be(kind == Result.Measured ? measured + 1 : measured);
            reader.Read().Should().BeTrue();
            if (injector != null)
            {
                var cleanup = (SharedReaderCleanup)Field(typeof(SharedDataReader), "_cleanup").GetValue(reader);
                cleanup.Should().NotBeNull("every streamed Shared result owns a deferred cleanup");
                cleanup.DispatchOverride = injector;
            }
            weak = new WeakReference(reader);
            return new object[] { reader };
        }

        // The owner a finalizer published, found by the injector it carries.
        private static SharedReaderCleanup Pending(Func<WaitCallback, object, bool> injector)
        {
            var next = Field(typeof(SharedReaderCleanup), "_next");
            for (var owner = (SharedReaderCleanup)Field(typeof(SharedReaderCleanup), "_pending").GetValue(null);
                owner != null; owner = (SharedReaderCleanup)next.GetValue(owner))
                if (ReferenceEquals(owner.DispatchOverride, injector)) return owner;
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object CachedSnapshot(SharedEngine engine)
        {
            var cache = ReadCache(engine);
            lock (cache.Gate) return cache.Snapshot;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference CachedPageCache(SharedEngine engine)
        {
            var cache = ReadCache(engine);
            lock (cache.Gate)
            {
                var snapshot = cache.Snapshot;
                var cached = (LiteEngine)snapshot.GetType().GetProperty("Engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(snapshot);
                return new WeakReference(((DiskService)Field(typeof(LiteEngine), "_disk").GetValue(cached)).Cache);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int? Pins(WeakReference cache) => (cache.Target as MemoryCache)?.PagesInUse;

        private static void PauseTimerDrain(bool paused)
        {
            lock (SharedReaderCleanup.TimerGate) SharedReaderCleanup.TimerPaused = paused;
        }

        private static BsonDocument Row(int id, int value) => new BsonDocument
        {
            ["_id"] = id, ["payload"] = new string('x', 1024), ["group"] = id % 2, ["value"] = value
        };

        private static void Verify(LiteDatabase db, int first)
        {
            var rows = db.GetCollection("docs").FindAll().OrderBy(row => row["_id"].AsInt32).ToArray();
            rows.Select(row => row["_id"].AsInt32).Should().Equal(Enumerable.Range(1, 160));
            rows.Should().OnlyContain(row => row["payload"].AsString == new string('x', 1024));
            (rows[0]["value"].IsNull ? 0 : rows[0]["value"].AsInt32).Should().Be(first);
        }

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool RootAllocated(SharedReaderCleanup cleanup) =>
            ((GCHandle)Field(typeof(SharedReaderCleanup), "_root").GetValue(cleanup)).IsAllocated;

        private static int ReaderCount(SharedEngine engine)
        {
            var readers = (Dictionary<Thread, int>)Field(typeof(SharedEngine), "_localReaders").GetValue(engine);
            lock (readers) return readers.Values.Sum();
        }

        // The cached snapshot, its gate and its idle timer live in the connection's read cache.
        private static SharedSnapshotCache ReadCache(SharedEngine engine) =>
            (SharedSnapshotCache)Field(typeof(SharedEngine), "_readCache").GetValue(engine);
    }
}
#endif
