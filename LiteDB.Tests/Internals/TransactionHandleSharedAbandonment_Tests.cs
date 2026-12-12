using System;
using System.Runtime.CompilerServices;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    [Collection("SharedOneFilePublication")]
    public class TransactionHandleSharedAbandonment_Tests
    {
#if NET8_0_OR_GREATER
        [OneFileTheory]
        [InlineData(true)]
        public void Mapped_Holder_context_does_not_root_abandoned_facade_or_open_handle(bool mapped) => Holder_context_does_not_root_abandoned_facade_or_open_handle(mapped);
#endif

#if NET8_0_OR_GREATER
        // W3-02-1: the pin's close callbacks are weak. A facade dropped without Dispose
        // after its last handle committed (or after a plain write, with no handle) left
        // its idle mapped pin owning the core and WRITE: once pressure ended that pin,
        // nothing exited the mapped writer, and the next local writer waited forever.
        [OneFileTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void Mapped_idle_tenure_of_an_abandoned_facade_releases_write_to_the_next_writer(bool handle)
        {
            using var file = new TempFile();
            var facade = AbandonIdleTenure(file, handle, out var completed);
            // Finalization, then a further collection that clears the resurrection-tracking
            // reference: the state in which the pin's weak close callback is gone.
            for (var attempt = 0; attempt < 200 && facade.IsAlive; attempt++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                if (facade.IsAlive) Thread.Sleep(10);
            }
            Assert.False(facade.IsAlive, "The abandoned facade was not collected.");

            // A different live thread writes through a new mapped facade. The old pin
            // yields main to its request; the writer then needs the mapped WRITE tenure.
            Exception error = null;
            var writer = new Thread(() => error = Record.Exception(() =>
            {
                using var db = new LiteDatabase(new SharedEngine(new EngineSettings { Filename = file, SharedOneFile = true }));
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            })) { IsBackground = true };
            writer.Start();
            // A wedged writer stays parked on this test's own temp file only.
            Assert.True(writer.Join(TimeSpan.FromSeconds(30)),
                "The next writer never obtained WRITE: the abandoned idle tenure kept it.");
            Assert.Null(error);
            for (var pass = 0; pass < 2; pass++)
            {
                using var cold = new LiteDatabase(file);
                Assert.NotNull(cold.GetCollection("rows").FindById(1));
                Assert.NotNull(cold.GetCollection("rows").FindById(2));
            }
            if (completed != null) Assert.Equal(LiteTransactionState.Committed, completed.State);
            GC.KeepAlive(completed);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference AbandonIdleTenure(string file, bool handle, out ILiteTransaction completed)
        {
            var engine = new SharedEngine(new EngineSettings { Filename = file, SharedOneFile = true });
            var db = new LiteDatabase(engine);
            completed = null;
            if (handle)
            {
                completed = db.BeginTransaction();
                completed.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                completed.Commit();
            }
            else db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            // Precondition: no active handle, and the facade retains an idle mapped pin.
            Assert.NotNull(engine.Pin);
            Assert.True(engine.Pin.IsIdle);
            return new WeakReference(engine, true);
        }
#endif

        [Theory]
        [InlineData(false)]
        public void Holder_context_does_not_root_abandoned_facade_or_open_handle(bool mapped)
        {
            using var file = new TempFile();
            var completed = Abandon(file, mapped, out var references);
            var retired = false;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                if (Array.TrueForAll(references, weak => !weak.IsAlive))
                {
                    try { using var probe = new LiteDatabase(file); retired = true; break; }
                    catch (System.IO.IOException) { }
                }
                Thread.Sleep(20);
            }
            Assert.True(retired, "The holder rooted the caller graph or failed to retire native admission.");
            Assert.All(references, weak => Assert.False(weak.IsAlive));
            Assert.Equal(LiteTransactionState.Committed, completed.State);
            for (var pass = 0; pass < 2; pass++)
            {
                using var cold = new LiteDatabase(file);
                Assert.NotNull(cold.GetCollection("rows").FindById(1));
                Assert.Null(cold.GetCollection("rows").FindById(2));
            }
            GC.KeepAlive(completed);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ILiteTransaction Abandon(string file, bool mapped, out WeakReference[] references)
        {
            LiteDatabase db = null;
            var engine = new SharedEngine(new EngineSettings { Filename = file, SharedOneFile = mapped,
                ReadTransform = (collection, value) => { GC.KeepAlive(db); return value; } });
            db = new LiteDatabase(engine);
            var ambient = new AsyncLocal<object>();
            ambient.Value = db;
            var completed = db.BeginTransaction();
            completed.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            completed.Commit();
            var active = db.BeginTransaction();
            active.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            references = new[] { new WeakReference(db), new WeakReference(engine), new WeakReference(active) };
            ambient.Value = null;
            return completed;
        }
    }
}
