using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // AS2-INPROC-01: concurrent LiteEngine.Dispose calls must elect one disposer. Both used to
    // roll back the same idle handle transaction, returning its new pages to the free list
    // twice and persisting a circular empty-page list.
    [Collection("DirectProcessHost")]
    public class EngineDisposeElection_Tests : IDisposable
    {
        private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-dispose-election-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public EngineDisposeElection_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try { Directory.Delete(_directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        [Fact]
        public void Concurrent_dispose_rolls_back_an_idle_handle_once_and_keeps_the_free_list_acyclic()
        {
            var engine = new LiteEngine(Filename);
            var db = new LiteDatabase(engine, disposeOnClose: false);
            var sibling = new LiteDatabase(Filename);
            var handle = db.BeginTransaction();
            handle.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["v"] = new string('a', 20000) });
            var header = typeof(LiteEngine).GetField("_header", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(engine);
            var failures = new List<Exception>();
            Thread first, second;
            lock (header)
            {
                // Both disposers reach the idle handle's rollback while its header write waits.
                first = Start(engine.Dispose, failures);
                BlockedInWait(first);
                second = Start(engine.Dispose, failures);
                BlockedInWait(second);
            }
            first.Join(Bound).Should().BeTrue();
            second.Join(Bound).Should().BeTrue();
            sibling.Dispose();

            FreeList(Filename).Should().NotContain("LOOP");
            lock (failures) failures.Should().BeEmpty("a competing Dispose waits for the elected disposer");
            using (var cold = new LiteDatabase(Filename))
                cold.GetCollection("rows").Count().Should().Be(0);
            FreeList(Filename).Should().NotContain("LOOP");
            GC.KeepAlive(handle);
        }

        [Fact]
        public void Dispose_reentered_on_the_disposing_thread_returns_without_waiting_for_itself()
        {
            var engine = new LiteEngine(Filename);
            var db = new LiteDatabase(engine, disposeOnClose: false);
            var sibling = new LiteDatabase(Filename);
            var handle = db.BeginTransaction();
            handle.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["v"] = new string('a', 20000) });
            var reentered = false;
            engine.GetMonitor().BeforeOwnerTransactionCleanup = _ =>
            {
                engine.Dispose();
                reentered = true;
            };
            var failures = new List<Exception>();
            var disposer = Start(engine.Dispose, failures);
            disposer.Join(Bound).Should().BeTrue("a nested Dispose on the disposing thread must not wait for itself");
            lock (failures) failures.Should().BeEmpty();
            sibling.Dispose();
            FreeList(Filename).Should().NotContain("LOOP");
            GC.KeepAlive(handle);
            GC.KeepAlive(reentered);
        }

        private static Thread Start(Action action, List<Exception> failures)
        {
            var thread = new Thread(() =>
            {
                try { action(); }
                catch (Exception error) { lock (failures) failures.Add(error); }
            }) { IsBackground = true };
            thread.Start();
            return thread;
        }

        private static void BlockedInWait(Thread thread) =>
            SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Bound).Should().BeTrue();

        // Walks the persisted empty-page list from the header (offset 60) through each page's next
        // pointer (offset 9); every listed page must be an empty page (type byte at offset 4).
        private static string FreeList(string filename)
        {
            var bytes = File.ReadAllBytes(filename);
            var id = BitConverter.ToUInt32(bytes, 60);
            var seen = new HashSet<uint>();
            while (id != uint.MaxValue && seen.Add(id))
            {
                bytes[(int)id * Constants.PAGE_SIZE + 4].Should().Be(0, "every free-list page must be empty");
                id = BitConverter.ToUInt32(bytes, (int)id * Constants.PAGE_SIZE + 9);
            }
            return string.Join("-", seen) + "->" + (id == uint.MaxValue ? "END" : "LOOP" + id);
        }
    }
}
