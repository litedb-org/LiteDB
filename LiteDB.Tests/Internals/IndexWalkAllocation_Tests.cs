#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Utils;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// The index walk allocates for the node it returns or adds, not for the nodes it visits. Test builds add a few
    /// debugging fields to slices and pages, so the limits have headroom over a production build.
    /// </summary>
    public class IndexWalkAllocation_Tests
    {
        private const int Rounds = 50;

        private readonly ITestOutputHelper _output;

        public IndexWalkAllocation_Tests(ITestOutputHelper output)
        {
            _output = output;
        }

        public static IEnumerable<object[]> Types() => new[]
        {
            BsonType.Int32, BsonType.Int64, BsonType.Double, BsonType.Guid, BsonType.ObjectId, BsonType.String
        }.Select(x => new object[] { x });

        private static BsonValue Key(BsonType type, int i) => type switch
        {
            BsonType.Int32 => i,
            BsonType.Int64 => (long)i,
            BsonType.Double => (double)i,
            BsonType.Guid => new Guid(i, 0, 0, new byte[8]),
            BsonType.ObjectId => new ObjectId(i, 0, 0, 0),
            _ => "key" + i.ToString("00000")
        };

        private long PerCall(string name, int calls, Action action)
        {
            for (var i = 0; i < 3; i++) action();

            var bytes = ThreadAllocation.Measure(action) / calls;
            _output.WriteLine($"{name}: {bytes} B");

            return bytes;
        }

        [Theory]
        [MemberData(nameof(Types))]
        public void Find_allocates_only_the_returned_node(BsonType type)
        {
            using var walk = new IndexWalkFixture(Enumerable.Range(0, 2000).Select(i => Key(type, i)), collation: new Collation("en-US/IgnoreCase"));
            var values = Enumerable.Range(0, Rounds).Select(i => Key(type, i * 39)).ToArray();

            this.PerCall("find " + type, Rounds, () =>
            {
                foreach (var value in values) if (walk.Find(value) == null) throw new InvalidOperationException("missing");
            }).Should().BeLessThan(300);
        }

        [Fact]
        public void Find_with_another_number_type_allocates_only_the_returned_node()
        {
            using var walk = new IndexWalkFixture(Enumerable.Range(0, 2000).Select(i => new BsonValue(i)));
            var values = Enumerable.Range(0, Rounds).Select(i => new BsonValue(i * 39L)).ToArray();

            this.PerCall("find Int64 in Int32", Rounds, () =>
            {
                foreach (var value in values) if (walk.Find(value) == null) throw new InvalidOperationException("missing");
            }).Should().BeLessThan(300);
        }

        [Theory]
        [MemberData(nameof(Types))]
        public void Missing_key_allocates_nothing(BsonType type)
        {
            using var walk = new IndexWalkFixture(Enumerable.Range(0, 2000).Select(i => Key(type, i * 2)));
            var values = Enumerable.Range(0, Rounds).Select(i => Key(type, i * 39 * 2 + 1)).ToArray();

            this.PerCall("miss " + type, Rounds, () =>
            {
                foreach (var value in values) if (walk.Find(value, order: Query.Descending) != null) throw new InvalidOperationException("found");
            }).Should().Be(0);
        }

        [Theory]
        [MemberData(nameof(Types))]
        public void Add_and_delete_allocate_only_their_nodes(BsonType type)
        {
            using var walk = new IndexWalkFixture(Enumerable.Range(0, 2000).Select(i => Key(type, i * 2)));
            // A node has a random number of levels and each level reads one neighbour's key: with only 50 nodes the
            // mean for strings varies from 720 to 970 bytes.
            const int nodes = 1900;
            var values = Enumerable.Range(0, nodes).Select(i => Key(type, i * 2 + 1)).ToArray();

            // Creating a page is not part of the walk.
            walk.EnsureRoom(Key(type, 5000));

            this.PerCall("add and delete " + type, nodes, () =>
            {
                foreach (var value in values) walk.Indexer.DeleteAll(walk.Add(value).Position);
            }).Should().BeLessThan(900);
        }

        [Fact]
        public void Reading_a_data_block_allocates_only_its_content_slice()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1, ["data"] = new byte[8000 * Rounds] } }, BsonAutoId.Int32);
            engine.BeginTrans();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Read, "docs", false);
            var data = new DataService(snapshot, 1000);
            var start = new IndexService(snapshot, Collation.Binary, 1000).Find(snapshot.CollectionPage.PK, 1, false, Query.Ascending).DataBlock;

            this.PerCall("data block", Rounds, () =>
            {
                var address = start;
                var counter = 0ul;
                while (data.TryRead(ref address, ref counter, out _)) { }
                if (counter < Rounds) throw new InvalidOperationException("the document must use one block per round");
            }).Should().BeLessThan(100);

            engine.Rollback();
        }

        [Fact]
        public void Passing_check_with_arguments_allocates_nothing()
        {
            var address = new PageAddress(1, 2);

            this.PerCall("check", Rounds, () =>
            {
                for (var i = 0; i < Rounds; i++)
                {
                    Constants.ENSURE(i >= 0, "one {0}", address);
                    Constants.ENSURE(i >= 0, "two {0} {1}", "text", i);
                }
            }).Should().Be(0);
        }

        [Fact]
        public void Cached_page_reads_share_one_stream_callback()
        {
            using var cache = new MemoryCache(new[] { 8 }, 8192 * 8);
            using var pool = new StreamPool(new StreamFactory(new MemoryStream(Enumerable.Repeat((byte)1, 8192 * 4).ToArray()), null), false);
            var state = new EngineState(null, new EngineSettings());
            using var reader = new DiskReader(state, cache, pool, pool);

            // Test builds count this fault marker on every read; its name costs a string.
            var marker = this.PerCall("fault marker", Rounds, () =>
            {
                for (var i = 0; i < Rounds; i++) Reachability.FaultPoint("SimulateDiskReadFail");
            });

            (this.PerCall("cached page read", Rounds * 2, () =>
            {
                for (var i = 0; i < Rounds; i++)
                {
                    reader.ReadPage(8192, false, FileOrigin.Data).Release();
                    reader.ReadPage(8192, false, FileOrigin.Log).Release();
                }
            }) - marker).Should().Be(0);
        }

        [Fact]
        public void Reader_that_reads_nothing_allocates_only_itself()
        {
            using var cache = new MemoryCache(new[] { 8 }, 8192 * 8);
            using var pool = new StreamPool(new StreamFactory(new MemoryStream(), null), false);
            var state = new EngineState(null, new EngineSettings());

            this.PerCall("unused reader", Rounds, () =>
            {
                for (var i = 0; i < Rounds; i++) new DiskReader(state, cache, pool, pool).Dispose();
            }).Should().BeLessThan(150);
        }
    }
}
#endif
