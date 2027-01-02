using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Objects that several transactions, pages or frames now use one after another: none may carry
    /// anything over from its previous use.
    /// </summary>
    public class TransactionReuse_Tests
    {
        private static CollectionPage NewCollectionPage() =>
            new CollectionPage(new PageBuffer(new byte[Constants.PAGE_SIZE], 0, 0), 1);

        [Fact]
        public void Vector_metadata_of_one_collection_page_does_not_reach_another()
        {
            var plain = NewCollectionPage();
            plain.InsertCollectionIndex("_id", "$._id", true);
            var vectors = NewCollectionPage();
            vectors.InsertCollectionIndex("_id", "$._id", true);
            vectors.InsertVectorIndex("embedding", "$.e", 8, VectorDistanceMetric.Cosine);

            var parsed = new CollectionPage(vectors.UpdateBuffer());
            foreach (var page in new[] { vectors, parsed })
            {
                page.GetVectorIndexMetadata("embedding").Dimensions.Should().Be(8);
                page.GetVectorIndexes().Should().ContainSingle();
            }
            foreach (var page in new[] { plain, NewCollectionPage(), new CollectionPage(plain.UpdateBuffer()) })
            {
                page.GetVectorIndexMetadata("embedding").Should().BeNull();
                page.GetVectorIndexes().Should().BeEmpty();
            }

            plain.DeleteCollectionIndex("embedding");
            parsed.DeleteCollectionIndex("embedding");
            parsed.GetVectorIndexes().Should().BeEmpty();
            vectors.GetVectorIndexes().Should().ContainSingle();
        }

        [Fact]
        public void A_recurring_index_expression_is_shared_and_stays_as_it_was_created()
        {
            // Not used by another test, so this one decides when it recurs.
            const string source = "UPPER($.SharedIndexName + '-' + $.Other)";
            CollectionIndex Stored()
            {
                var buffer = new BufferSlice(new byte[1024], 0, 1024);
                using (var writer = new BufferWriter(buffer)) new CollectionIndex(1, 0, "computed", source, false).UpdateBuffer(writer);
                using var reader = new BufferReader(buffer);
                return new CollectionIndex(reader);
            }

            for (var i = 0; i < 3; i++) _ = Stored().BsonExpr;
            var shared = Stored().BsonExpr;
            Stored().BsonExpr.Should().BeSameAs(shared);

            // Other callers still get their own instance, which they may change.
            var own = BsonExpression.Create(source, new BsonDocument { ["p"] = 1 });
            own.Should().NotBeSameAs(shared);
            BsonExpression.Create(source).Should().NotBeSameAs(shared);
            own.Fields.Clear();

            Parallel.For(0, 32, i =>
            {
                var document = new BsonDocument { ["SharedIndexName"] = "n" + i, ["Other"] = "x" };
                for (var n = 0; n < 50; n++)
                    Stored().BsonExpr.TryGetSingleIndexKey(document, Collation.Binary, out var key).Should().BeTrue();
                Stored().BsonExpr.ExecuteScalar(document).AsString.Should().Be("N" + i + "-X");
            });

            var fresh = BsonExpression.Create(source);
            shared.Source.Should().Be(fresh.Source);
            shared.Fields.Should().BeEquivalentTo(fresh.Fields);
            shared.Parameters.Count.Should().Be(0);
            shared.IsIndexable.Should().Be(fresh.IsIndexable);
            shared.IsImmutable.Should().Be(fresh.IsImmutable);
        }

        [Fact]
        public void An_index_works_while_its_shared_expression_is_evicted_and_created_again()
        {
            using var db = new LiteDatabase(new MemoryStream());
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("total", "$.A + $.B").Should().BeTrue();
            for (var i = 0; i < 40; i++)
            {
                rows.Insert(new BsonDocument { ["_id"] = i, ["A"] = i, ["B"] = 1000 });
                if (i % 10 != 9) continue;
                // More different expressions than the process-wide cache holds.
                for (var n = 0; n <= ParsedExpressionCache.Capacity; n++) BsonExpression.Create($"$.X + {i * 1000 + n}");
            }
            rows.Query().Where("$.A + $.B = 1017").Single()["_id"].AsInt32.Should().Be(17);
            rows.Query().OrderBy("$.A + $.B").ToDocuments().Select(x => x["_id"].AsInt32).Should().Equal(Enumerable.Range(0, 40));
        }

        [Fact]
        public void One_page_object_reports_the_same_frames_as_one_per_frame()
        {
            using var test = new WalTestDatabase(null);
            test.Seed("docs");
            using var pinned = test.Engine.Query("docs", new Query());
            pinned.Read().Should().BeTrue();
            var update = new Thread(() =>
            {
                // Checkpoints under a reader retire slots, whose witnesses are replayed before the frame.
                for (var value = 1; value <= 30; value++)
                {
                    test.Update("docs", value);
                    if (value % 10 == 0) test.Engine.Checkpoint();
                }
            });
            update.Start();
            update.Join();

            var disk = (DiskService)typeof(LiteEngine).GetField("_disk", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(test.Engine);
            var checksums = (WalChecksum)typeof(DiskService).GetField("_checksums", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(disk);
            checksums.Retirement.Slots.Should().NotBeEmpty();

            List<(long, FileOrigin, uint, uint, bool, bool, uint, ulong, ulong, long, uint)> Read(bool reuse, out int objects)
            {
                var pages = new HashSet<PageBuffer>();
                var frames = WalRetirementReader.Read(new MemoryStream(test.Log.ToArray()), checksums, disk.GetFileLength(FileOrigin.Log), reusePage: reuse)
                    .SelectPlain(page =>
                    {
                        pages.Add(page);
                        return (page.Position, page.Origin, page.ReadUInt32(BasePage.P_PAGE_ID), page.ReadUInt32(BasePage.P_TRANSACTION_ID),
                            page.ReadBool(BasePage.P_IS_CONFIRMED), page.WalFrame.Retired, page.WalFrame.Count, page.WalFrame.Digest,
                            page.WalFrame.Contribution, page.WalFrame.Sequence, Crc32C.Update(0, page.Array, page.Offset, Constants.PAGE_SIZE));
                    }).ToList();
                objects = pages.Count;
                return frames;
            }

            var expected = Read(false, out var separate);
            var actual = Read(true, out var reused);
            actual.Should().Equal(expected);
            separate.Should().Be(expected.Count);
            var witnesses = expected.Count(x => x.Item6);
            witnesses.Should().BeGreaterThan(0);
            reused.Should().Be(witnesses + 1, "only replayed witnesses have a page of their own");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_reader_that_could_not_open_a_file_keeps_reporting_that_failure(bool data)
        {
            using var cache = new MemoryCache(new[] { 8 }, 8192 * 8);
            var failing = new FailingFactory();
            using var good = new StreamPool(new StreamFactory(new MemoryStream(Enumerable.Repeat((byte)1, 8192 * 4).ToArray()), null), false);
            using var bad = new StreamPool(failing, false);
            var state = new EngineState(null, new EngineSettings());
            var reader = data ? new DiskReader(state, cache, bad, good) : new DiskReader(state, cache, good, bad);
            var badOrigin = data ? FileOrigin.Data : FileOrigin.Log;

            Action read = () => reader.ReadPage(8192, false, badOrigin);
            var first = read.Should().Throw<IOException>().Which;
            read.Should().Throw<IOException>().Which.Should().BeSameAs(first);
            failing.Opened.Should().Be(1);
            reader.ReadPage(8192, false, data ? FileOrigin.Log : FileOrigin.Data).Release();
            reader.Dispose();
            read.Should().Throw<ObjectDisposedException>();

            // The next reader tries again.
            using var next = data ? new DiskReader(state, cache, bad, good) : new DiskReader(state, cache, good, bad);
            Action retry = () => next.ReadPage(8192, false, badOrigin);
            retry.Should().Throw<IOException>().Which.Should().NotBeSameAs(first);
            cache.LoadingPages.Should().Be(0);
        }

        private sealed class FailingFactory : IStreamFactory
        {
            internal int Opened;
            public string Name => "failing";
            public bool CloseOnDispose => true;
            public Stream GetStream(bool canWrite, bool sequencial, bool validationOnly = false) => throw new IOException("open " + ++Opened);
            public long GetLength() => 0;
            public bool Exists() => true;
            public void Delete() { }
            public bool IsLocked() => false;
            public void TrimCapacity(Stream stream) { }
            public void Dispose() { }
        }
    }
}
