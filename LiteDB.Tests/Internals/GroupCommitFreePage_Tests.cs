#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Internals
{
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitFreePage_Tests
    {
        // One document per data page: two never fit in 8 KiB. A's surviving document is
        // smaller, so its page sits in another free-data slot than C's pages: C's own
        // free-list bookkeeping then never loads Q, which would mask a stale latest read.
        private const int Payload = 6000;
        private const int SurvivorPayload = 4500;
        private static readonly int[] Seeds = Enumerable.Range(1, 24).ToArray();

        [Fact]
        public async Task Pending_free_list_links_are_not_capped_at_the_durable_prefix()
        {
            using var file = new TempFile();
            var settings = new EngineSettings
            {
                Filename = file.Filename, DurableCommits = true, CompactStorage = CompactStorageMode.Legacy
            };
            uint p, q, r;
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var disk = (DiskService)typeof(LiteEngine).GetField("_disk", flags).GetValue(engine);
                var header = (HeaderPage)typeof(LiteEngine).GetField("_header", flags).GetValue(engine);
                disk.CommitGroup.Should().NotBeNull("the scenario needs a grouped device barrier");
                var rows = db.GetCollection("rows");

                // Small seeds keep the _id index page alive with spare node capacity,
                // so none of the following transactions needs a new index page.
                foreach (var id in Seeds) rows.Insert(Small(id));
                rows.Insert(new[] { Large(101, 0x11), Large(102, 0x12), Large(103, 0x13) });
                db.Checkpoint();
                rows.DeleteMany(Query.In("_id", new BsonArray(new BsonValue[] { 101, 102, 103 }))).Should().Be(3);
                db.Checkpoint();

                // Checkpointed empty chain P -> Q -> R.
                p = header.FreeEmptyPageList;
                var pageP = Dump(db, p);
                pageP["pageType"].AsString.Should().Be("Empty");
                q = (uint)pageP["nextPageID"].AsInt32;
                q.Should().BeLessOrEqualTo(header.LastPageID);
                var pageQ = Dump(db, q);
                pageQ["pageType"].AsString.Should().Be("Empty");
                r = (uint)pageQ["nextPageID"].AsInt32;
                r.Should().BeLessOrEqualTo(header.LastPageID);
                Dump(db, r)["pageType"].AsString.Should().Be("Empty");
                new[] { p, q, r }.Distinct().Should().HaveCount(3);

                using var held = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var confirmed = 0;
                var barriers = 0;
                EngineState.SimulateProcessCrash = phase =>
                {
                    if (phase == "wal-after-index-confirmation") Interlocked.Increment(ref confirmed);
                    if (phase != "wal-before-durable-flush" || Interlocked.Increment(ref barriers) != 1) return;
                    held.Set();
                    release.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                };

                Task<Exception> Run(Action action) => Task.Factory.StartNew(() =>
                {
                    try { action(); return null; }
                    catch (Exception error) { return error; }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

                async Task Confirmed(int count)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (Volatile.Read(ref confirmed) < count && DateTime.UtcNow < deadline) await Task.Delay(5);
                    Volatile.Read(ref confirmed).Should().Be(count);
                }

                Task<Exception> a = null, b = null, c = null;
                try
                {
                    // A consumes P and Q, confirms and parks on its grouped barrier.
                    a = Run(() => rows.Insert(new[] { Large(201, 0xA1), Large(202, 0xA2, SurvivorPayload) }));
                    held.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
                    await Confirmed(1);
                    header.FreeEmptyPageList.Should().Be(r, "A consumed P and Q");

                    // B deletes A's document on P: P is relinked in front of the live R.
                    b = Run(() => rows.Delete(201).Should().BeTrue());
                    await Confirmed(2);
                    header.FreeEmptyPageList.Should().Be(p, "B's deleted P now heads the live free list");

                    // C consumes two pages: it must see B's P (next R), never the
                    // durable Empty(P, next Q), and must never reuse A's live Q.
                    c = Run(() => rows.Insert(new[] { Large(301, 0xC1), Large(302, 0xC2) }));
                    await Confirmed(3);
                    barriers.Should().Be(1, "every commit is still pending behind A's barrier");
                    // Readers stay on the durable prefix while the barrier is held.
                    rows.FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Seeds);
                }
                finally
                {
                    release.Set();
                    try
                    {
                        foreach (var task in new[] { a, b, c }.Where(x => x != null))
                        {
                            (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(20)))).Should().BeSameAs(task);
                            (await task).Should().BeNull();
                        }
                    }
                    finally { EngineState.SimulateProcessCrash = null; }
                }

                Verify(db);
                // Placement: C took P and R; A's surviving document still owns Q.
                Owner(db, p).Should().Be(0xC1);
                Owner(db, q).Should().Be(0xA2);
                Owner(db, r).Should().Be(0xC2);
                db.Checkpoint();
                Verify(db);
            }

            for (var open = 0; open < 3; open++)
            {
                using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename });
                Verify(reopened);
                Owner(reopened, p).Should().Be(0xC1);
                Owner(reopened, q).Should().Be(0xA2);
                Owner(reopened, r).Should().Be(0xC2);
                reopened.Checkpoint();
            }
        }

        // ~170 bytes each: the seed data page keeps too little room for a large document.
        private static BsonDocument Small(int id) => new BsonDocument { ["_id"] = id, ["v"] = id, ["pad"] = new string('s', 150) };

        private static BsonDocument Large(int id, byte fill, int length = Payload) =>
            new BsonDocument { ["_id"] = id, ["blob"] = Enumerable.Repeat(fill, length).ToArray() };

        private static BsonDocument Dump(LiteDatabase db, uint pageID) =>
            db.Execute($"SELECT $ FROM $dump({pageID})").ToEnumerable().Single().AsDocument;

        /// <summary>Fill byte of the single large document stored on a data page.</summary>
        private static int Owner(LiteDatabase db, uint pageID)
        {
            var page = Dump(db, pageID);
            page["pageType"].AsString.Should().Be("Data");
            page["collection"].AsString.Should().Be("rows");
            page["itemsCount"].AsInt32.Should().Be(1);
            // Resolve placement from the page itself: read its committed raw bytes.
            var bytes = RawPage(db, pageID);
            var hits = new[] { 0xA1, 0xA2, 0xC1, 0xC2 }.Where(fill => Contains(bytes, (byte)fill)).ToArray();
            hits.Should().ContainSingle();
            return hits[0];
        }

        private static byte[] RawPage(LiteDatabase db, uint pageID)
        {
            // $dump does not expose content; locate the page through the engine's own read path.
            var engine = (LiteEngine)typeof(LiteDatabase).GetField("_engine", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(db);
            var walIndex = engine.GetWalIndex();
            var disk = (DiskService)typeof(LiteEngine).GetField("_disk", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            var version = walIndex.PinSnapshot();
            try
            {
                var position = walIndex.GetPageIndex(pageID, version, out _);
                var origin = position == long.MaxValue ? FileOrigin.Data : FileOrigin.Log;
                if (origin == FileOrigin.Data) position = BasePage.GetPagePosition(pageID);
                var reader = disk.GetReader();
                try
                {
                    var buffer = reader.ReadPage(position, false, origin);
                    try { return buffer.ToArray(); }
                    finally { buffer.Release(); }
                }
                finally { reader.Dispose(); }
            }
            finally { walIndex.UnpinSnapshot(version); }
        }

        private static bool Contains(byte[] bytes, byte fill)
        {
            var run = 0;
            foreach (var b in bytes)
            {
                run = b == fill ? run + 1 : 0;
                if (run >= 1000) return true;
            }
            return false;
        }

        private static void Verify(LiteDatabase db)
        {
            var rows = db.GetCollection("rows");
            var expected = Seeds.Concat(new[] { 202, 301, 302 }).ToArray();
            rows.FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected);
            rows.Find(Query.All("_id")).Select(x => x["_id"].AsInt32).Should().Equal(expected.OrderBy(x => x));
            rows.Count().Should().Be(expected.Length);
            ((object)rows.FindById(201)).Should().BeNull();
            foreach (var (id, fill, length) in new[] { (202, 0xA2, SurvivorPayload), (301, 0xC1, Payload), (302, 0xC2, Payload) })
            {
                var doc = rows.FindById(id);
                ((object)doc).Should().NotBeNull();
                doc["_id"].AsInt32.Should().Be(id);
                doc["blob"].AsBinary.Should().Equal(Enumerable.Repeat((byte)fill, length));
            }
            foreach (var id in Seeds) rows.FindById(id)["v"].AsInt32.Should().Be(id);
        }
    }
}
#endif
