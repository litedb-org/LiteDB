#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Utils;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Allocated bytes that a transaction costs whatever its operations do. Each limit lies between the
    /// measured cost and the cost of the dictionaries, iterators, closures and copies used before.
    /// </summary>
    public class TransactionAllocation_Tests
    {
        private const int Repeat = 100;
        private readonly ITestOutputHelper _output;

        public TransactionAllocation_Tests(ITestOutputHelper output) => _output = output;

        private long PerCall(string what, int calls, Action action)
        {
            var bytes = ThreadAllocation.Measure(action) / calls;
            _output.WriteLine($"{what}: {bytes} bytes");
            return bytes;
        }

        private static BsonDocument Doc(int id, int size = 40) => new BsonDocument { ["_id"] = id, ["Key"] = 5, ["Value"] = 7, ["Payload"] = new string('p', size) };

        // Without automatic checkpoints: a checkpoint is measured on its own. The log never has to grow its array.
        private static LiteEngine Open(params string[] collections)
        {
            var engine = new LiteEngine(new EngineSettings
            {
                DataStream = new MemoryStream(), LogStream = new MemoryStream(16 * 1024 * 1024), CompactStorage = CompactStorageMode.Legacy
            });
            engine.Pragma("CHECKPOINT", 0);
            foreach (var name in collections)
            {
                engine.Insert(name, Enumerable.Range(1, 20).Select(id => Doc(id)), BsonAutoId.Int32);
                engine.EnsureIndex(name, "Key", "$.Key", false);
            }
            return engine;
        }

        [Fact]
        public void An_empty_transaction()
        {
            using var engine = Open();
            void Run()
            {
                engine.BeginTrans();
                engine.Commit();
            }
            Run();
            PerCall("empty transaction", Repeat, () => { for (var i = 0; i < Repeat; i++) Run(); }).Should().BeLessThan(680);
        }

        [Fact]
        public void Committing_a_few_changed_pages()
        {
            using var engine = Open("docs");
            var documents = new[] { Doc(3) };
            long Run()
            {
                engine.BeginTrans();
                documents[0]["Value"] = documents[0]["Value"].AsInt32 + 1;
                engine.Update("docs", documents).Should().Be(1);
                return ThreadAllocation.Measure(() => engine.Commit());
            }
            for (var i = 0; i < 5; i++) Run();
            var bytes = Enumerable.Range(0, Repeat).Sum(_ => Run()) / Repeat;
            _output.WriteLine($"commit of an update: {bytes} bytes");
            bytes.Should().BeLessThan(1900);
        }

        [Fact]
        public void Opening_a_snapshot_to_write()
        {
            using var engine = Open("docs");
            long Run()
            {
                engine.BeginTrans();
                var transaction = engine.GetMonitor().GetThreadTransaction();
                var bytes = ThreadAllocation.Measure(() => transaction.CreateSnapshot(LockMode.Write, "docs", false));
                engine.Rollback();
                return bytes;
            }
            for (var i = 0; i < 5; i++) Run();
            var bytes = Enumerable.Range(0, Repeat).Sum(_ => Run()) / Repeat;
            _output.WriteLine($"write snapshot: {bytes} bytes");
            bytes.Should().BeLessThan(1640);
        }

        [Fact]
        public void The_expressions_of_a_collection_that_was_opened_before()
        {
            using var engine = Open("docs");
            CollectionPage Page()
            {
                engine.BeginTrans();
                var page = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Read, "docs", false).CollectionPage;
                engine.Rollback();
                return page;
            }
            void Evaluate(CollectionPage page)
            {
                foreach (var index in page.GetCollectionIndexes()) index.BsonExpr.Should_be_scalar();
            }
            for (var i = 0; i < 3; i++) Evaluate(Page());

            var pages = Enumerable.Range(0, Repeat).Select(_ => Page()).ToArray();
            PerCall("index expressions of a page", Repeat, () => { foreach (var page in pages) Evaluate(page); }).Should().BeLessThan(16);
        }

        [Fact]
        public void Extending_the_file_by_a_page()
        {
            const int Pages = 50;
            using var engine = Open("docs");
            engine.BeginTrans();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Write, "docs", false);
            // Leave enough free frames in the cache for the new pages below.
            var cache = snapshot.CollectionPage.Buffer.Cache;
            foreach (var frame in Enumerable.Range(0, Pages * 2).Select(_ => cache.NewPage()).ToArray()) cache.DiscardPage(frame);
            var bytes = PerCall("new page", Pages, () => { for (var i = 0; i < Pages; i++) snapshot.NewPage<DataPage>(); });
            engine.Rollback();
            bytes.Should().BeLessThan(4000, "a copy of the header page alone takes 8 KB");
        }

        [Fact]
        public void Reading_the_first_page_of_each_file()
        {
            using var cache = new MemoryCache(new[] { 8 }, 8192 * 8);
            using var pool = new StreamPool(new StreamFactory(new MemoryStream(Enumerable.Repeat((byte)1, 8192 * 4).ToArray()), null), false);
            var state = new EngineState(null, new EngineSettings());
            void Run()
            {
                using var reader = new DiskReader(state, cache, pool, pool);
                reader.ReadPage(8192, false, FileOrigin.Data).Release();
                reader.ReadPage(8192, false, FileOrigin.Log).Release();
            }
            Run();
            var marker = PerCall("fault markers", Repeat, () => { for (var i = 0; i < Repeat * 2; i++) Reachability.FaultPoint("SimulateDiskReadFail"); });
            (PerCall("reader", Repeat, () => { for (var i = 0; i < Repeat; i++) Run(); }) - marker).Should().BeLessThan(330);
        }

        [Fact]
        public void Verifying_a_frame_before_a_checkpoint()
        {
            using var file = new TempFile();
            using var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, CompactStorage = CompactStorageMode.Legacy, DurableCommits = false });
            engine.Pragma("CHECKPOINT", 0);
            engine.Insert("docs", Enumerable.Range(1, 20).Select(id => Doc(id)), BsonAutoId.Int32);
            long Checkpoint(int updates)
            {
                for (var i = 0; i < updates; i++) engine.Update("docs", new[] { Doc(3) }).Should().Be(1);
                return ThreadAllocation.Measure(() => engine.Checkpoint());
            }
            Checkpoint(50);
            // Both checkpoints copy the same page; only the number of WAL frames differs.
            var few = Checkpoint(50);
            var many = Checkpoint(50 + Repeat * 5);
            var bytes = (many - few) / (Repeat * 5);
            _output.WriteLine($"frame: {bytes} bytes");
            bytes.Should().BeLessThan(160);
        }
    }

    internal static class TransactionAllocationExtensions
    {
        internal static void Should_be_scalar(this BsonExpression expression)
        {
            if (!expression.IsScalar) throw new InvalidOperationException(expression.Source);
        }
    }
}
#endif
