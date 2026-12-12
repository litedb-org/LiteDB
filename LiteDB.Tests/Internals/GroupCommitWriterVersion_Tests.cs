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
using LiteDB.Vector;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Internals
{
    [Collection(NativeFileSyncCollection.Name)]
    public class GroupCommitWriterVersion_Tests
    {
        [Theory]
        [InlineData("drop")]
        [InlineData("delete")]
        public async Task Vector_census_reads_pending_foreign_pages_at_the_writer_version(string operation)
        {
            using var file = new TempFile();
            var settings = new EngineSettings { Filename = file.Filename, DurableCommits = true };
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var disk = (DiskService)typeof(LiteEngine).GetField("_disk", flags).GetValue(engine);
                var header = (HeaderPage)typeof(LiteEngine).GetField("_header", flags).GetValue(engine);
                disk.CommitGroup.Should().NotBeNull("the scenario needs a grouped device barrier");
                var vectors = db.GetCollection("vectors");
                var other = db.GetCollection("other");
                vectors.Insert(Enumerable.Range(1, VectorCount).Select(id => new BsonDocument
                    { ["_id"] = id, ["v"] = new BsonVector(new[] { (float)id, (float)(id % 7) }) }));
                vectors.EnsureIndex("vec_idx", "$.v", new VectorIndexOptions(2, VectorDistanceMetric.Euclidean)).Should().BeTrue();
                other.Insert(new BsonDocument { ["_id"] = 1, ["value"] = "seed" });
                db.Checkpoint();
                header.FreeEmptyPageList.Should().Be(uint.MaxValue, "A must extend the file, not reuse pages");
                var dataPages = disk.GetFileLength(FileOrigin.Data) / PAGE_SIZE;

                using var gate = new GroupCommitBarrierGate();
                Task<Exception> a = null, b = null;
                try
                {
                    // A appends new pages past the data file's end and parks on its barrier.
                    a = GroupCommitBarrierGate.Run(() => other.Insert(new BsonDocument { ["_id"] = 2, ["payload"] = new string('x', 40000) }));
                    gate.Held();
                    await gate.Confirmed(1);
                    ((long)header.LastPageID).Should().BeGreaterOrEqualTo(dataPages, "A's pages exist only in the WAL");

                    // B's ownership census scans every page ID, A's pending pages too.
                    b = operation == "drop"
                        ? GroupCommitBarrierGate.Run(() => vectors.DropIndex("vec_idx").Should().BeTrue())
                        : GroupCommitBarrierGate.Run(() => vectors.Delete(1).Should().BeTrue());
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (!b.IsCompleted && gate.ConfirmedCount < 2 && DateTime.UtcNow < deadline) await Task.Delay(5);
                    if (b.IsCompleted) (await b).Should().BeNull("a pending foreign commit must not fail the census");
                    gate.ConfirmedCount.Should().Be(2, "B confirmed behind A's barrier");
                    gate.Barriers.Should().Be(1);
                }
                finally { await gate.ReleaseAndAwait(a, b); }

                VerifyVectors(db, operation);
                db.Checkpoint();
                VerifyVectors(db, operation);
            }

            for (var open = 0; open < 3; open++)
            {
                using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename });
                VerifyVectors(reopened, operation);
                reopened.Checkpoint();
            }
        }

        [Fact]
        public async Task Failed_caller_upload_stages_against_a_pending_grouped_upload()
        {
            using var file = new TempFile();
            var settings = new EngineSettings { Filename = file.Filename, DurableCommits = true };
            var content = Enumerable.Range(0, 300 * 1024).Select(i => (byte)(i * 31 + 7)).ToArray();
            var unrelated = Enumerable.Repeat((byte)0x5A, 1000).ToArray();
            using (var engine = new LiteEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var disk = (DiskService)typeof(LiteEngine).GetField("_disk", flags).GetValue(engine);
                disk.CommitGroup.Should().NotBeNull("the scenario needs a grouped device barrier");
                // Both collections exist, so A's upload has no collection-map callback and groups.
                using (var source = new MemoryStream(unrelated)) db.FileStorage.Upload("unrelated", "unrelated.bin", source);
                using (var source = new MemoryStream()) db.FileStorage.Upload("asset", "asset.bin", source);
                db.Checkpoint();

                using var gate = new GroupCommitBarrierGate();
                using var failed = new ManualResetEventSlim();
                Exception uploadError = null;
                Task<Exception> a = null, b = null;
                try
                {
                    a = GroupCommitBarrierGate.Run(() =>
                    {
                        using var source = new MemoryStream(content);
                        db.FileStorage.Upload("asset", "asset.bin", source);
                    });
                    gate.Held();
                    await gate.Confirmed(1);

                    // B replaces A's pending content inside its own transaction; the
                    // source fails, so B keeps the transaction and then commits it.
                    b = GroupCommitBarrierGate.Run(() =>
                    {
                        db.BeginTrans().Should().BeTrue();
                        try { db.FileStorage.Upload("asset", "asset.bin", new FailingStream()); }
                        catch (Exception error) { uploadError = error; }
                        failed.Set();
                        db.Commit();
                    });
                    failed.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
                    uploadError.Should().BeOfType<IOException>().Which.Message.Should().Be(FailingStream.Message);
                    gate.Barriers.Should().Be(1, "A is still pending while B makes its staging decision");
                }
                finally { await gate.ReleaseAndAwait(a, b); }

                VerifyFiles(db, content, unrelated);
                db.Checkpoint();
                VerifyFiles(db, content, unrelated);
            }

            for (var open = 0; open < 3; open++)
            {
                using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename });
                VerifyFiles(reopened, content, unrelated);
                reopened.Checkpoint();
            }
        }

        private const int VectorCount = 40;

        private static void VerifyVectors(LiteDatabase db, string operation)
        {
            var vectors = db.GetCollection("vectors");
            var expected = Enumerable.Range(operation == "delete" ? 2 : 1, operation == "delete" ? VectorCount - 1 : VectorCount);
            vectors.FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(expected);
            foreach (var id in expected)
                vectors.FindById(id)["v"].AsVector.Should().Equal((float)id, (float)(id % 7));
            var indexes = db.GetCollection("$indexes").Query().Where("collection = 'vectors'").ToDocuments()
                .Select(x => x["name"].AsString).ToArray();
            if (operation == "drop") indexes.Should().NotContain("vec_idx");
            else
            {
                indexes.Should().Contain("vec_idx");
                vectors.Query().TopKNear("$.v", new[] { 2f, 2f }, 1).ToDocuments().Single()["_id"].AsInt32.Should().Be(2);
            }
            var other = db.GetCollection("other");
            other.FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 });
            other.FindById(1)["value"].AsString.Should().Be("seed");
            other.FindById(2)["payload"].AsString.Should().Be(new string('x', 40000));
        }

        private static void VerifyFiles(LiteDatabase db, byte[] content, byte[] unrelated)
        {
            foreach (var (id, expected) in new[] { ("asset", content), ("unrelated", unrelated) })
            {
                var info = db.FileStorage.FindById(id);
                ((object)info).Should().NotBeNull();
                info.Length.Should().Be(expected.Length);
                using var downloaded = new MemoryStream();
                db.FileStorage.Download(id, downloaded);
                downloaded.ToArray().Should().Equal(expected);
            }
            var chunks = db.GetCollection("_chunks").FindAll().Select(x => x["_id"]).ToArray();
            chunks.Where(x => x["f"] == "asset").Select(x => x["n"].AsInt32).Should().Equal(0, 1);
            chunks.Where(x => x["f"] == "unrelated").Select(x => x["n"].AsInt32).Should().Equal(0);
        }

        private sealed class FailingStream : Stream
        {
            public const string Message = "source failed before delivering any byte";
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => throw new IOException(Message);
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
#endif
