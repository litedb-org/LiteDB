#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Internals.SharedOneFilePublicationFixture;

namespace LiteDB.Internals
{
    // Abandoned Shared results (#3135) under the retained writer tenure of the default
    // one-file path: what an abandoned result holds, who waits for it, and that its
    // deferred cleanup returns the tenure through the pin's holder.
    [Collection("SharedReaderCleanup")]
    public class SharedOneFileTenureAbandonedReader_Tests
    {
        // A write query streams under the writer ownership: its result is a hold on the
        // tenure pin. No budget, pressure or idle limit ends a held tenure, so every other
        // writer waits until the collected result's cleanup has run.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Abandoned_write_query_keeps_the_tenure_until_its_deferred_cleanup_hands_off(bool peerIsAnotherFacade)
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            using var other = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var peer = peerIsAnotherFacade ? other : engine;
            var table = engine.MappedReaderTable;
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            var reaper = (Timer)Field(typeof(SharedReaderCleanup), "Reaper").GetValue(null);
            SharedReaderCleanup.Reaping = true; // or the first reader of this process starts it again
            reaper.Change(Timeout.Infinite, Timeout.Infinite);
            try
            {
                var weak = AbandonWriteQuery(engine);
                var pin = engine.Pin;
                pin.Should().NotBeNull("a writable one-file connection streams a write query under its tenure pin");
                pin.IsIdle.Should().BeFalse("the escaping result is a hold on the tenure");
                table.HasReaders.Should().BeFalse("a result under writer ownership publishes no generation record");

                using var entered = new ManualResetEventSlim();
                var write = Task.Factory.StartNew(() =>
                {
                    entered.Set();
                    return peer.Insert("other", new[] { new BsonDocument { ["_id"] = 1, ["value"] = "peer" } }, BsonAutoId.Int32);
                }, TaskCreationOptions.LongRunning);
                entered.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
                write.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("a held tenure is not handed off to a waiting writer");
                ReferenceEquals(engine.Pin, pin).Should().BeTrue();

                SharedAbandonedReader_Tests.Collect();
                weak.IsAlive.Should().BeFalse();
                write.Wait(TimeSpan.FromMilliseconds(300)).Should().BeFalse("finalizers only publish the cleanup owner; the hold stays until the reaper runs");
                pin.IsIdle.Should().BeFalse();

                reaper.Change(20, 20);
                write.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the deferred cleanup returns the hold and the waiting writer is admitted");
                write.Result.Should().Be(1);
                // The first tenure ended on its own holder thread (engine closed, WRITE and
                // main released there); the cleanup only returned its hold.
                pin.WaitReleased();
                ReferenceEquals(engine.Pin, pin).Should().BeFalse("the held tenure ended through its holder once the hold was returned");
                SharedAbandonedReader_Tests.Collect();
                Volatile.Read(ref finalized).Should().Be(0, "the cleanup must dispose the cursor before its pages finalize");

                // The connection that abandoned the result keeps working on a new tenure.
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 2, ["value"] = "owner" } }, BsonAutoId.Int32).Should().Be(1);
            }
            finally
            {
                reaper.Change(20, 20);
                SharedAbandonedReader_Tests.Collect();
                PageBuffer.FinalizedInUse = null;
            }
            other.Dispose();
            engine.Dispose();
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            files.WriteIsFree();
            using var reopened = new LiteDatabase(files.Filename);
            Verify(reopened, 0);
            reopened.GetCollection("other").FindAll().Select(row => row["value"].AsString).OrderBy(value => value)
                .Should().Equal("owner", "peer");
        }

        // The creating thread is gone and nothing can dispose the result: the tenure's holder
        // ends it as abandoned without waiting for a collection, and the later cleanup of the
        // collected result must be harmless for the successor's tenure.
        [OneFileFact]
        public void Exited_owner_of_an_abandoned_write_query_does_not_strand_the_tenure_or_its_successor()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var table = engine.MappedReaderTable;
            var reaper = (Timer)Field(typeof(SharedReaderCleanup), "Reaper").GetValue(null);
            SharedReaderCleanup.Reaping = true; // or the first reader of this process starts it again
            reaper.Change(Timeout.Infinite, Timeout.Infinite);
            try
            {
                WeakReference weak = null;
                SharedMutexPin pin = null;
                Exception error = null;
                var owner = new Thread(() =>
                {
                    try { weak = AbandonWriteQuery(engine); pin = engine.Pin; }
                    catch (Exception ex) { error = ex; }
                }) { IsBackground = true };
                owner.Start();
                owner.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();
                error.Should().BeNull();
                pin.Should().NotBeNull();

                // No collection has happened: the write is admitted because the holder saw
                // its owner thread exit, not because the result was cleaned up.
                var write = Task.Factory.StartNew(() =>
                    engine.Insert("other", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32), TaskCreationOptions.LongRunning);
                write.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("an exited owner's held tenure ends as abandoned");
                write.Result.Should().Be(1);
                pin.WaitReleased();
                var successor = engine.Pin;

                SharedAbandonedReader_Tests.Collect();
                weak.IsAlive.Should().BeFalse();
                reaper.Change(20, 20);
                var pending = Field(typeof(SharedReaderCleanup), "_pending");
                SpinWait.SpinUntil(() => pending.GetValue(null) == null, TimeSpan.FromSeconds(5)).Should().BeTrue();
                Thread.Sleep(100);
                // The stale cleanup returned a hold of the ended pin only.
                if (successor != null && ReferenceEquals(engine.Pin, successor))
                    successor.IsIdle.Should().BeTrue("a stale result's cleanup must not touch the successor's counters");
                engine.Insert("other", new[] { new BsonDocument { ["_id"] = 2 } }, BsonAutoId.Int32).Should().Be(1);
            }
            finally { reaper.Change(20, 20); SharedAbandonedReader_Tests.Collect(); }
            engine.Dispose();
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            files.WriteIsFree();
            using var reopened = new LiteDatabase(files.Filename);
            Verify(reopened, 0);
            reopened.GetCollection("other").Count().Should().Be(2);
        }

        // Dev's lease-file cases on the mapped reader table: the creating thread may exit and
        // the facade may be disposed before the result is collected.
        [OneFileTheory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void Collected_mapped_stream_releases_pages_and_generation_before_reopen(bool closeFacade, bool ownerExits)
        {
            using var files = new SharedOneFilePublicationFixture();
            var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var table = engine.MappedReaderTable;
            var finalized = 0;
            PageBuffer.FinalizedInUse = _ => Interlocked.Increment(ref finalized);
            try
            {
                WeakReference weak = null;
                if (ownerExits)
                {
                    Exception error = null;
                    var owner = new Thread(() =>
                    {
                        try { weak = AbandonRead(engine); }
                        catch (Exception ex) { error = ex; }
                    }) { IsBackground = true };
                    owner.Start();
                    owner.Join(TimeSpan.FromSeconds(5)).Should().BeTrue();
                    error.Should().BeNull();
                }
                else weak = AbandonRead(engine);
                table.HasReaders.Should().BeTrue("the escaping result publishes its generation in the mapped table");
                if (closeFacade) engine.Dispose();
                SharedAbandonedReader_Tests.Collect();
                weak.IsAlive.Should().BeFalse();
                Volatile.Read(ref finalized).Should().Be(0, "an abandoned streamed result must dispose its pinned pages before they finalize");
                SpinWait.SpinUntil(() => !table.HasReaders, TimeSpan.FromSeconds(5)).Should()
                    .BeTrue("deferred cleanup must clear the generation record");
                engine.Dispose();
                SharedAbandonedReader_Tests.Collect();
                Volatile.Read(ref finalized).Should().Be(0);
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should()
                    .BeTrue("the released result must not keep the process participant mapped");
                files.WriteIsFree();
                // Default selection: the next Shared connection is a one-file participant again.
                using (var writer = new LiteDatabase(new ConnectionString { Filename = files.Filename, Connection = ConnectionType.Shared }))
                {
                    Verify(writer, 0);
                    writer.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "peer" });
                }
                using var reopened = new LiteDatabase(files.Filename);
                Verify(reopened, 0);
                reopened.GetCollection("other").FindById(1)["value"].AsString.Should().Be("peer");
            }
            finally { engine.Dispose(); SharedAbandonedReader_Tests.Collect(); PageBuffer.FinalizedInUse = null; }
        }

        [OneFileFact]
        public void Collecting_one_mapped_result_preserves_another_live_snapshot()
        {
            using var files = new SharedOneFilePublicationFixture();
            using var engine = new SharedEngine(files.Settings) { PinIdleLimit = LongIdle };
            var table = engine.MappedReaderTable;
            var weak = AbandonRead(engine);
            using (var live = engine.Query("docs", new Query()))
            {
                SharedAbandonedReader_Tests.Collect();
                weak.IsAlive.Should().BeFalse();
                var ids = new List<int>();
                while (live.Read())
                {
                    ids.Add(live.Current["_id"].AsInt32);
                    live.Current["payload"].AsString.Should().Be(new string('x', 1024));
                }
                ids.OrderBy(id => id).Should().Equal(Enumerable.Range(1, 160));
            }
            SpinWait.SpinUntil(() => !table.HasReaders, TimeSpan.FromSeconds(5)).Should().BeTrue();
            engine.Dispose();
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            using var reopened = new LiteDatabase(files.Filename);
            Verify(reopened, 0);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference AbandonWriteQuery(SharedEngine engine)
        {
            var reader = engine.Query("docs", new Query { ForUpdate = true });
            reader.Should().BeOfType<SharedDataReader>();
            reader.Read().Should().BeTrue();
            return new WeakReference(reader);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference AbandonRead(SharedEngine engine)
        {
            var reader = engine.Query("docs", new Query());
            reader.Should().BeOfType<SharedDataReader>("the result must exceed the buffering budget");
            reader.Read().Should().BeTrue();
            return new WeakReference(reader);
        }

        private static FieldInfo Field(Type type, string name) =>
            type.GetField(name, BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic);
    }
}
#endif
