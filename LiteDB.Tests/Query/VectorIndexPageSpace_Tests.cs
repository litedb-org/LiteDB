using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// The nodes of a vector index are as long as its vectors. A page is listed as free only if it takes another node of
    /// that length: a listed page without the space failed every later insert with error 999, which stops the engine.
    /// </summary>
    public class VectorIndexPageSpace_Tests : IDisposable
    {
        private static readonly MethodInfo AutoTransaction = typeof(LiteEngine).GetMethod("AutoTransaction", BindingFlags.NonPublic | BindingFlags.Instance);

        // Node levels are random. Pin them, so that every run searches the same graphs.
        private readonly Func<Random> _previousLevelRandom = VectorIndexService.LevelRandomFactory;

        public VectorIndexPageSpace_Tests() => VectorIndexService.LevelRandomFactory = () => new Random(1);

        public void Dispose() => VectorIndexService.LevelRandomFactory = _previousLevelRandom;

        // The usual sizes of embeddings, and both sides of each size at which one node less fits into a page or the
        // vector moves out of the node.
        public static IEnumerable<object[]> Dimensions()
        {
            var usual = new[] { 1, 2, 3, 64, 128, 256, 300, 384, 512, 640, 768, 1000, 1024, 1536, 2048, 3072, 4096 };
            var limits = Enumerable.Range(200, 2_000).Where(x => NodesPerPage(x) != NodesPerPage(x + 1)).SelectMany(x => new[] { x, x + 1 });
            return usual.Concat(limits).Distinct().OrderBy(x => x).Select(x => new object[] { x });
        }

        [Theory]
        [MemberData(nameof(Dimensions))]
        public void Index_takes_inserts_deletes_and_updates(int dimensions)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var rows = Create(db, "rows", dimensions);
            var perPage = NodesPerPage(dimensions);
            var count = Math.Min(perPage * 2, 12) + 3;

            for (var i = 1; i <= count; i++) rows.Insert(Document(i, dimensions));
            Verify(engine, db, "rows", dimensions, Enumerable.Range(1, count));

            // Free space in the middle of the pages and use it again.
            for (var i = 1; i <= count; i += 2) rows.Delete(i).Should().BeTrue();
            Verify(engine, db, "rows", dimensions, Enumerable.Range(1, count).Where(x => x % 2 == 0));
            for (var i = 1; i <= count; i += 2) rows.Insert(Document(i, dimensions));
            Verify(engine, db, "rows", dimensions, Enumerable.Range(1, count));

            rows.Update(new BsonDocument { ["_id"] = 2, ["v"] = Vector(100, dimensions) }).Should().BeTrue();
            rows.Update(new BsonDocument { ["_id"] = 3 }).Should().BeTrue();
            Verify(engine, db, "rows", dimensions, Enumerable.Range(1, count).Where(x => x != 2 && x != 3));
            Nearest(rows, 100, dimensions).Should().Be(2);
        }

        [Fact]
        public void Every_length_of_a_node_fits_into_a_listed_page()
        {
            for (var dimensions = 1; dimensions <= ushort.MaxValue; dimensions++)
            {
                var length = NodeLength(dimensions);
                for (var free = length; free < length + 8; free++)
                {
                    if (VectorIndexPage.FreeListSlot(free, length) == 0 && free < length + BasePage.SLOT_SIZE)
                        throw new InvalidOperationException($"{free} free bytes are not enough for {dimensions} dimensions.");
                }
                (VectorIndexPage.FreeListSlot(PAGE_SIZE - PAGE_HEADER_SIZE, length) == 0).Should().BeTrue();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Index_on_existing_documents_goes_on_after_reopening_and_rebuild(bool shared)
        {
            // A rebuild and Shared mode leave files beside the database.
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "litedb-pagespace-" + Guid.NewGuid().ToString("n")));
            try
            {
                Goes_on_after_reopening_and_rebuild(Path.Combine(directory.FullName, "vectors.db"), shared);
            }
            finally
            {
                directory.Delete(true);
            }
        }

        private static void Goes_on_after_reopening_and_rebuild(string filename, bool shared)
        {
            var connection = new ConnectionString { Filename = filename, Connection = shared ? ConnectionType.Shared : ConnectionType.Direct };
            using (var db = new LiteDatabase(connection))
            {
                db.GetCollection("rows").Insert(Enumerable.Range(1, 10).Select(i => Document(i, 768)));
                Create(db, "rows", 768);
                db.BeginTrans();
                db.GetCollection("rows").Insert(Document(11, 768));
                db.Rollback();
            }
            using (var db = new LiteDatabase(connection))
            {
                db.GetCollection("rows").Insert(Enumerable.Range(11, 10).Select(i => Document(i, 768)));
                db.Rebuild();
                db.GetCollection("_rebuild_errors").Count().Should().Be(0);
                db.GetCollection("rows").Insert(Document(21, 768));
            }

            using var engine = new LiteEngine(filename);
            using var reopened = new LiteDatabase(engine, disposeOnClose: false);
            Verify(engine, reopened, "rows", 768, Enumerable.Range(1, 21));
        }

        // Written by 6.0.0-prerelease.355, see tools/VectorFreePagesFixture.
        [Theory]
        [InlineData("ok.db", false)]
        [InlineData("failed.db", false)]
        [InlineData("failed.db", true)]
        public void File_of_a_prerelease_takes_inserts_again(string entry, bool rebuild)
        {
            using var file = new TempFile();
            Extract(entry, file.Filename);
            var stored = new[] { (Dimensions: 512, Count: 3), (Dimensions: 768, Count: 2), (Dimensions: 1024, Count: 1), (Dimensions: 1536, Count: 1) };

            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, AutoRebuild = rebuild }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                var backup = FileHelper.GetSuffixFile(file.Filename, "-backup", false);
                File.Exists(backup).Should().Be(rebuild);
                File.Delete(backup);

                foreach (var (dimensions, count) in stored)
                {
                    var name = "d" + dimensions;
                    TooFull(engine, name, dimensions).Should().Be(rebuild ? 0 : 1);
                    db.GetCollection(name).Count().Should().Be(count);
                    for (var i = count + 1; i <= 12; i++) db.GetCollection(name).Insert(Document(i, dimensions));
                }
            }

            using (var engine = new LiteEngine(file.Filename))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                foreach (var (dimensions, _) in stored) Verify(engine, db, "d" + dimensions, dimensions, Enumerable.Range(1, 12));
            }
        }

        // Two pages without space for a node come before the one with space.
        [Theory]
        [InlineData(364)]
        [InlineData(466)]
        [InlineData(636)]
        [InlineData(976)]
        public void Pages_that_are_too_full_leave_the_list_one_after_the_other(int dimensions)
        {
            using var file = new TempFile();
            Extract("list.db", file.Filename);
            var name = "d" + dimensions;
            var perPage = NodesPerPage(dimensions);
            var ids = Enumerable.Range(1, perPage * 3 + 1).Where(x => x != 1 && x != perPage + 1).ToList();

            using (var engine = new LiteEngine(file.Filename))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                Pages(engine, name).Count(x => x.Listed).Should().Be(3);
                TooFull(engine, name, dimensions).Should().Be(2);

                db.BeginTrans();
                db.GetCollection(name).Insert(Document(100, dimensions));
                db.Rollback();
                TooFull(engine, name, dimensions).Should().Be(2);

                db.GetCollection(name).Insert(Document(1, dimensions));
                Verify(engine, db, name, dimensions, ids.Concat(new[] { 1 }));
            }

            using (var engine = new LiteEngine(file.Filename))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                for (var id = 100; id < 110; id++) db.GetCollection(name).Insert(Document(id, dimensions));
                foreach (var id in ids) db.GetCollection(name).Delete(id).Should().BeTrue();
                Verify(engine, db, name, dimensions, Enumerable.Range(100, 10).Concat(new[] { 1 }));
            }
        }

        [Fact]
        public void A_long_list_of_full_pages_is_cleared_within_the_page_limit()
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var rows = Create(db, "rows", 1024);
            for (var i = 1; i <= 60; i++) rows.Insert(Document(i, 1024));

            // List every page by the rule of the prereleases: 1,400 free bytes are enough.
            Write(engine, "rows", (transaction, snapshot, metadata) =>
            {
                var list = metadata.Reserved;
                foreach (var id in snapshot.GetVectorPages().ToList())
                    snapshot.AddOrRemoveFreeVectorList(snapshot.GetPage<VectorIndexPage>(id), 0, ref list);
                metadata.Reserved = list;
            });
            TooFull(engine, "rows", 1024).Should().Be(60);

            Write(engine, "rows", (transaction, snapshot, metadata) =>
            {
                transaction.MaxTransactionSize = 10;
                var list = metadata.Reserved;
                snapshot.GetFreeVectorPage(NodeLength(1024), ref list).ItemsCount.Should().Be(0);
                list.Should().Be(uint.MaxValue);
                transaction.MaxObservedTransactionSize.Should().BeInRange(10, 15);
                throw new OperationCanceledException();
            });
            TooFull(engine, "rows", 1024).Should().Be(60);

            rows.Insert(Document(61, 1024));
            Verify(engine, db, "rows", 1024, Enumerable.Range(1, 61));
        }

        private static void Write(LiteEngine engine, string collection, Action<TransactionService, Snapshot, VectorIndexMetadata> action)
        {
            try
            {
                AutoTransaction.MakeGenericMethod(typeof(bool)).Invoke(engine, new object[]
                {
                    new Func<TransactionService, bool>(transaction =>
                    {
                        var snapshot = transaction.CreateSnapshot(LockMode.Write, collection, false);
                        action(transaction, snapshot, snapshot.CollectionPage.GetVectorIndexes().Single().Metadata);
                        return snapshot.CollectionPage.IsDirty = true;
                    })
                });
            }
            catch (TargetInvocationException error) when (error.InnerException is OperationCanceledException)
            {
                // rolled back
            }
        }

        private static void Extract(string entry, string filename)
        {
            using var archive = ZipFile.OpenRead(ArtifactFixtures.Path("VectorFreePages_6_0_0_prerelease_355.zip"));
            archive.GetEntry(entry).ExtractToFile(filename);
        }

        private static int TooFull(LiteEngine engine, string collection, int dimensions) =>
            Pages(engine, collection).Count(x => x.Listed && x.FreeBytes < NodeLength(dimensions) + BasePage.SLOT_SIZE);

        private static void Verify(LiteEngine engine, LiteDatabase db, string collection, int dimensions, IEnumerable<int> ids)
        {
            var rows = db.GetCollection(collection);
            foreach (var id in ids) Nearest(rows, id, dimensions).Should().Be(id);

            var pages = Pages(engine, collection);
            pages.Sum(x => x.Nodes).Should().Be(rows.FindAll().Count(x => x["v"].IsVector));
            foreach (var page in pages)
            {
                var takesAnother = page.FreeBytes >= Math.Max(MAX_INDEX_LENGTH, NodeLength(dimensions) + BasePage.SLOT_SIZE);
                page.Listed.Should().Be(takesAnother, "page {0} has {1} free bytes", page.PageID, page.FreeBytes);
            }
        }

        private static List<(uint PageID, int Nodes, int FreeBytes, bool Listed)> Pages(LiteEngine engine, string collection) =>
            (List<(uint, int, int, bool)>)AutoTransaction.MakeGenericMethod(typeof(List<(uint, int, int, bool)>)).Invoke(engine, new object[]
            {
                new Func<TransactionService, List<(uint, int, int, bool)>>(transaction =>
                {
                    var snapshot = transaction.CreateSnapshot(LockMode.Read, collection, false);
                    var listed = new HashSet<uint>();
                    var previous = uint.MaxValue;
                    for (var id = snapshot.CollectionPage.GetVectorIndexes().Single().Metadata.Reserved; id != uint.MaxValue;)
                    {
                        listed.Add(id).Should().BeTrue("the list has no circle");
                        var page = snapshot.GetPage<VectorIndexPage>(id);
                        page.PrevPageID.Should().Be(previous);
                        previous = id;
                        id = page.NextPageID;
                    }
                    return snapshot.GetVectorPages().SelectPlain(id =>
                    {
                        var page = snapshot.GetPage<VectorIndexPage>(id);
                        (page.PageListSlot == 0).Should().Be(listed.Contains(id));
                        return (id, (int)page.ItemsCount, page.FreeBytes, listed.Contains(id));
                    }).ToList();
                })
            });

        private static ILiteCollection<BsonDocument> Create(LiteDatabase db, string name, int dimensions)
        {
            var rows = db.GetCollection(name);
            rows.EnsureIndex("v", "$.v", new VectorIndexOptions((ushort)dimensions, VectorDistanceMetric.Euclidean)).Should().BeTrue();
            return rows;
        }

        private static int NodeLength(int dimensions) => VectorIndexNode.GetLength(dimensions, out _);

        private static int NodesPerPage(int dimensions) =>
            (PAGE_SIZE - PAGE_HEADER_SIZE) / (NodeLength(dimensions) + BasePage.SLOT_SIZE);

        private static BsonDocument Document(int id, int dimensions) => new BsonDocument { ["_id"] = id, ["v"] = Vector(id, dimensions) };

        // The same values as in the fixture, except for one dimension, where they would all be equal.
        private static BsonVector Vector(int id, int dimensions) => dimensions < 64
            ? new BsonVector(Enumerable.Repeat((float)id, dimensions).ToArray())
            : new BsonVector(Enumerable.Range(0, dimensions).Select(i => (float)(i % (id + 1))).ToArray());

        private static int Nearest(ILiteCollection<BsonDocument> rows, int id, int dimensions) =>
            rows.Query().TopKNear("$.v", Vector(id, dimensions).Values, 1).ToList().Single()["_id"].AsInt32;
    }
}
