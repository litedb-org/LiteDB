#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // The abandoned-result rules of #3135 on the mapped reader table, and on the cached
    // snapshots of both Shared paths, with nothing in the test keeping the result's graph alive.
    [Collection("SharedReaderCleanup")]
    public class SharedOneFileAbandonedReader_Tests
    {
        public enum Result { Cold, Warm, Measured, Retired }

        // Cold: private leased snapshot. Warm: cursor on the process/connection cached snapshot.
        // Measured: the same behind the writer-pressure wrapper. Retired: the cached snapshot was
        // replaced, so only the abandoned result still reaches its engine and generation.
        [OneFileTheory]
        [InlineData(true, Result.Cold, false)]
        [InlineData(true, Result.Cold, true)]
        [InlineData(true, Result.Warm, false)]
        [InlineData(true, Result.Warm, true)]
        [InlineData(true, Result.Measured, false)]
        [InlineData(true, Result.Measured, true)]
        [InlineData(true, Result.Retired, false)]
        [InlineData(true, Result.Retired, true)]
        public void Rejected_dispatch_keeps_the_mapped_generation_and_pins_until_the_timer_retry(bool oneFile, Result kind, bool throws) =>
            RejectedDispatch(oneFile, kind, throws);

        // The lease-file path with the coordination page: runs wherever that page is supported.
        [MappedTheory]
        [InlineData(false, Result.Cold, false)]
        [InlineData(false, Result.Warm, true)]
        [InlineData(false, Result.Measured, false)]
        [InlineData(false, Result.Retired, true)]
        public void Rejected_dispatch_keeps_the_leased_generation_and_pins_until_the_timer_retry(bool oneFile, Result kind, bool throws) =>
            RejectedDispatch(oneFile, kind, throws);

        private static void RejectedDispatch(bool oneFile, Result kind, bool throws)
        {
            using var files = new SharedOneFilePublicationFixture();
            var settings = oneFile ? files.Settings : new EngineSettings { Filename = files.Filename, SharedOneFile = false };
            using var engine = new SharedEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            using var writer = new SharedEngine(settings);
            using var writerDb = new LiteDatabase(writer, disposeOnClose: false);
            if (kind != Result.Cold) SharedOneFileWarmReads_Tests.Warm(engine, db);
            var table = engine.MappedReaderTable;
            (table != null).Should().Be(oneFile);
            var readers = (ISharedReaderRegistry)Field(typeof(SharedEngine), "_readers").GetValue(engine);
            readers.LiveVersions().Should().BeEmpty();
            var idlePins = kind == Result.Cold ? 0 : CachedPins(engine);
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            var reaper = (Timer)Field(typeof(SharedReaderCleanup), "Reaper").GetValue(null);
            SharedReaderCleanup.Reaping = true; // or the first reader of this process starts it again
            reaper.Change(Timeout.Infinite, Timeout.Infinite);
            SharedReaderCleanup cleanup = null;
            var attempts = 0;
            var retry = 0;
            Func<WaitCallback, object, bool> dispatch = (callback, state) =>
            {
                Interlocked.Increment(ref attempts);
                if (Volatile.Read(ref retry) != 0) return ThreadPool.UnsafeQueueUserWorkItem(callback, state);
                if (throws) throw new OutOfMemoryException("Injected dispatch failure.");
                return false;
            };
            try
            {
                // Nothing below keeps the result, its cleanup owner or its snapshot reachable:
                // only the product may protect the cursor, pages and registration from the GC.
                var weak = Abandon(engine, kind, dispatch);
                var versions = readers.LiveVersions();
                versions.Should().HaveCount(1, "the escaping result publishes exactly its generation");
                if (kind == Result.Warm || kind == Result.Measured)
                    CachedPins(engine).Should().BeGreaterThan(idlePins, "the open cursor pins pages of the cached snapshot");
                if (kind == Result.Retired)
                {
                    System.Threading.Tasks.Task.Run(() => writerDb.GetCollection("docs").Update(Row(1, 1))).GetAwaiter().GetResult();
                    for (var i = 0; i < 3; i++) db.GetCollection("docs").FindById(1)["value"].AsInt32.Should().Be(1);
                    readers.LiveVersions().Should().Equal(versions, "only the abandoned result still pins a generation");
                }
                SharedAbandonedReader_Tests.Collect();
                weak.IsAlive.Should().BeFalse();
                Volatile.Read(ref attempts).Should().Be(0, "finalizers must only publish owners, never dispatch or dispose them");
                readers.LiveVersions().Should().Equal(versions, "a registration finalizer must not precede the deferred cursor disposal");
                cleanup = Pending(dispatch);
                cleanup.Should().NotBeNull("the result's finalizer must have published its cleanup owner");

                Action drain = SharedReaderCleanup.Drain;
                drain.Should().NotThrow("queue failures must be contained by the reaper");
                Volatile.Read(ref attempts).Should().BeGreaterThan(0);
                RootAllocated(cleanup).Should().BeTrue();
                readers.LiveVersions().Should().Equal(versions, "a rejected owner must keep its generation until its cursor is disposed");
                ReaderCount(engine).Should().Be(1);
                SharedAbandonedReader_Tests.Collect();
                Volatile.Read(ref finalized).Should().Be(0, "rejection must retain the pinned resource graph");

                Volatile.Write(ref retry, 1);
                reaper.Change(20, 20);
                SpinWait.SpinUntil(() => !RootAllocated(cleanup) && ReaderCount(engine) == 0, TimeSpan.FromSeconds(5)).Should()
                    .BeTrue("the periodic timer must retry a rejected owner without another explicit drain");
                Volatile.Read(ref attempts).Should().BeGreaterThan(1);
                readers.LiveVersions().Should().BeEmpty();
                // A wrapper the cleanup cannot see through would leave the cursor to its own
                // finalizer, which marks it disposed without releasing its enumerator.
                if (kind == Result.Warm || kind == Result.Measured)
                    CachedPins(engine).Should().Be(idlePins, "the deferred disposal must release the cursor's pages in the retained snapshot");
                SharedAbandonedReader_Tests.Collect();
                Volatile.Read(ref finalized).Should().Be(0);
            }
            finally
            {
                Volatile.Write(ref retry, 1);
                reaper.Change(20, 20);
                try { cleanup?.Dispose(); SharedAbandonedReader_Tests.Collect(); }
                finally { PageBuffer.FinalizedInUse = null; }
            }

            var first = kind == Result.Retired ? 1 : 0;
            writer.Dispose();
            engine.Dispose();
            if (oneFile) SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should()
                .BeTrue("the released result must not keep the process participant mapped");
            using (var peer = new SharedEngine(settings))
            using (var peerDb = new LiteDatabase(peer, disposeOnClose: false))
            {
                Verify(peerDb, first);
                peerDb.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "peer" });
                peerDb.Checkpoint();
            }
            using var reopened = new LiteDatabase(files.Filename);
            Verify(reopened, first);
            reopened.GetCollection("other").FindById(1)["value"].AsString.Should().Be("peer");
            if (oneFile) files.WriteIsFree();
            Volatile.Read(ref finalized).Should().Be(0);
        }

        [OneFileFact]
        public void Collected_mapped_mutex_reader_does_not_end_its_callers_explicit_transaction()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings);
            var table = engine.MappedReaderTable;
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            try
            {
                engine.BeginTrans().Should().BeTrue();
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                var weak = Abandon(engine, Result.Cold, null);
                table.HasReaders.Should().BeFalse("a transaction's result streams under its writer ownership, without a generation record");
                SharedAbandonedReader_Tests.Collect();
                weak.IsAlive.Should().BeFalse();
                var users = Field(typeof(SharedEngine), "_databaseUsers");
                var gate = Field(typeof(SharedEngine), "_useLock").GetValue(engine);
                SpinWait.SpinUntil(() => { lock (gate) return (int)users.GetValue(engine) == 1; }, TimeSpan.FromSeconds(5))
                    .Should().BeTrue("the reaper must have released the result's engine user before transaction completion");
                // Rollback must still own the transaction after off-thread reader cleanup.
                engine.Rollback().Should().BeTrue();
                engine.Dispose();
                SharedAbandonedReader_Tests.Collect();
                Volatile.Read(ref finalized).Should().Be(0);
            }
            finally { SharedAbandonedReader_Tests.Collect(); PageBuffer.FinalizedInUse = null; }
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            files.WriteIsFree();
            using var reopened = new LiteDatabase(files.Filename);
            Verify(reopened, 0);
            reopened.GetCollection("other").Count().Should().Be(0);
        }

        [OneFileFact]
        public void Collected_mapped_transaction_reader_does_not_change_open_cursors_under_its_owner() =>
            SharedAbandonedReader_Tests.OpenCursorsUnderOwner(oneFile: true);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference Abandon(SharedEngine engine, Result kind, Func<WaitCallback, object, bool> dispatch)
        {
            var hits = engine.CoordinatedReadHits;
            var measured = engine.MeasuredStreamingReaders;
            engine.ForceCoordinatedYield = kind == Result.Measured;
            IBsonDataReader reader;
            try { reader = engine.Query("docs", new Query()); }
            finally { engine.ForceCoordinatedYield = false; }
            reader.Should().BeOfType<SharedDataReader>("the result must exceed the buffering budget");
            engine.CoordinatedReadHits.Should().Be(kind == Result.Cold ? hits : hits + 1);
            engine.MeasuredStreamingReaders.Should().Be(kind == Result.Measured ? measured + 1 : measured);
            reader.Read().Should().BeTrue();
            var cleanup = (SharedReaderCleanup)Field(typeof(SharedDataReader), "_cleanup").GetValue(reader);
            cleanup.Should().NotBeNull("every streamed Shared result owns a deferred cleanup");
            cleanup.DispatchOverride = dispatch;
            return new WeakReference(reader);
        }

        // The owner a finalizer published, found by the injector it carries.
        private static SharedReaderCleanup Pending(Func<WaitCallback, object, bool> dispatch)
        {
            var next = Field(typeof(SharedReaderCleanup), "_next");
            for (var owner = (SharedReaderCleanup)Field(typeof(SharedReaderCleanup), "_pending").GetValue(null);
                owner != null; owner = (SharedReaderCleanup)next.GetValue(owner))
                if (ReferenceEquals(owner.DispatchOverride, dispatch)) return owner;
            return null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int CachedPins(SharedEngine engine)
        {
            var cache = (SharedSnapshotCache)Field(typeof(SharedEngine), "_readCache").GetValue(engine);
            lock (cache.Gate)
                return ((DiskService)Field(typeof(LiteEngine), "_disk").GetValue(cache.Snapshot.Engine)).Cache.PagesInUse;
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
    }
}
#endif
