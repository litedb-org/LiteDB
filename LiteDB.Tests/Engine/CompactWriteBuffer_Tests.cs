using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>The rented encode buffer has one owner and goes back to the pool however a write ends.</summary>
    public class CompactWriteBuffer_Tests
    {
        private static BsonDocument Document(int id, int size, int vector = 1) => new BsonDocument
        {
            ["_id"] = id,
            ["Payload"] = new byte[size],
            ["Values"] = new BsonArray(Enumerable.Range(0, 200).Select(i => new BsonValue(i))),
            ["Vector"] = new BsonVector(new float[vector])
        };

        private static LiteDatabase Open(MemoryStream data) => new LiteDatabase(new LiteEngine(new EngineSettings
        {
            DataStream = data, LogStream = new MemoryStream(), CompactStorage = CompactStorageMode.Compact
        }));

        [Fact]
        public void Growing_detaching_and_disposing_twice_return_every_buffer_once()
        {
            CompactDocumentBuffer.Outstanding = 0;
            var document = Document(1, 100_000);
            byte[] exact;
            using (var writer = new CompactDocumentWriter(new SchemaCatalog()))
            {
                CompactDocumentBuffer.Outstanding.Should().Be(1);
                exact = writer.Encode(document);
                CompactDocumentBuffer.Outstanding.Should().Be(1, "growing returns the smaller buffer");
            }
            CompactDocumentBuffer.Outstanding.Should().Be(0);

            var encoder = new CompactDocumentWriter(new SchemaCatalog(), capacity: 1);
            encoder.TryEncode(document, out var length).Should().BeTrue();
            var plan = new DocumentStorageCodec.WritePlan(document, length, encoder.DetachBuffer());
            encoder.Dispose();
            CompactDocumentBuffer.Outstanding.Should().Be(1, "the plan owns the detached buffer");
            var stored = new byte[length];
            DocumentStorageCodec.Write(plan, new BufferWriter(stored));
            stored.Should().Equal(exact);
            var copy = plan;
            plan.Dispose();
            copy.Dispose();
            CompactDocumentBuffer.Outstanding.Should().Be(0);
        }

        [Fact]
        public void Returned_buffers_contain_no_document_content()
        {
            var secret = Enumerable.Repeat((byte)0xA7, 5000).ToArray();
            using (var writer = new CompactDocumentWriter(new SchemaCatalog()))
                writer.Encode(new BsonDocument { ["Secret"] = secret }).Should().NotBeNull();
            // The shared pool hands a thread its last returned array of a size first.
            foreach (var size in new[] { 512, 1024, 2048, 4096, 8192 })
            {
                var array = ArrayPool<byte>.Shared.Rent(size);
                try { ContainsRun(array, 0xA7, 64).Should().BeFalse(); }
                finally { ArrayPool<byte>.Shared.Return(array); }
            }
        }

        [Theory]
        [InlineData("grow")]
        [InlineData("reset")]
        [InlineData("dispose")]
        public void Content_is_cleared_when_the_buffer_gives_it_up(string how)
        {
            // The shared pool hands a thread its last returned array of a size first.
            var watched = ArrayPool<byte>.Shared.Rent(128);
            ArrayPool<byte>.Shared.Return(watched);
            var buffer = new CompactDocumentBuffer(128);
            try
            {
                buffer.Write(Enumerable.Repeat((byte)0xA7, 100).ToArray());
                ContainsRun(watched, 0xA7, 100).Should().BeTrue("the buffer must use the array this test watches");
                if (how == "grow") buffer.Reserve(1000);
                else if (how == "reset") buffer.Reset();
                else buffer.Dispose();
                ContainsRun(watched, 0xA7, 1).Should().BeFalse();
            }
            finally { buffer.Dispose(); }
        }

        [Fact]
        public void The_encoder_returns_its_element_array_without_document_data()
        {
            BsonDocument Row(int id) => new BsonDocument
            {
                ["_id"] = id, ["FirstLongFieldName"] = 1, ["SecondLongFieldName"] = 2, ["Text"] = new string('p', 40)
            };
            ElementArrayComesBackClean(Row, compact: true);
        }

        /// <summary>
        /// Prepare the third document of a collection and require that the pooled array for its elements
        /// was returned, and that it holds no name or value any more.
        /// </summary>
        internal static void ElementArrayComesBackClean(Func<int, BsonDocument> row, bool compact)
        {
            using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), CompactStorage = CompactStorageMode.Compact });
            engine.Insert("docs", new[] { row(1), row(2) }, BsonAutoId.Int32);
            engine.BeginTrans().Should().BeTrue();
            var snapshot = engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Write, "docs", false);
            var document = row(3);

            // The shared pool hands a thread its last returned array of a size first.
            var pool = ArrayPool<KeyValuePair<string, BsonValue>>.Shared;
            var watched = pool.Rent(document.Count);
            pool.Return(watched, true);
            using (var plan = DocumentStorageCodec.PrepareWrite(document, snapshot))
                (plan.Payload != null).Should().Be(compact, "the test must reach the code it is about");
            var rented = pool.Rent(document.Count);
            try
            {
                ReferenceEquals(rented, watched).Should().BeTrue("the array must go back to the pool");
                rented.All(element => element.Key == null && element.Value is null).Should().BeTrue("it must be cleared first");
            }
            finally { pool.Return(rented, true); }
            engine.Rollback();
        }

        private static bool ContainsRun(byte[] bytes, byte value, int length)
        {
            var run = 0;
            foreach (var item in bytes) if ((run = item == value ? run + 1 : 0) == length) return true;
            return false;
        }

        [Theory]
        [InlineData("commit")]
        [InlineData("rollback")]
        [InlineData("fallback")]
        [InlineData("encoder")]
        [InlineData("insert")]
        [InlineData("update")]
        public void Every_outcome_of_a_write_returns_its_buffer(string outcome)
        {
            using var data = new MemoryStream();
            using (var db = Open(data))
            {
                var docs = db.GetCollection("docs");
                docs.Insert(Enumerable.Range(1, 5).Select(id => Document(id, 3000)));
                db.Checkpoint();
                CompactDocumentBuffer.Outstanding = 0;

                void Fails(Action write, string message)
                {
                    db.BeginTrans().Should().BeTrue();
                    docs.Insert(Document(6, 3000));
                    write.Should().Throw<LiteException>().WithMessage(message);
                }

                switch (outcome)
                {
                    case "commit":
                        docs.Insert(Document(6, 50_000));
                        docs.Update(Document(6, 90_000)).Should().BeTrue();
                        docs.Update(Document(6, 10)).Should().BeTrue();
                        docs.Delete(6).Should().BeTrue();
                        break;
                    case "rollback":
                        db.BeginTrans().Should().BeTrue();
                        docs.Insert(Enumerable.Range(6, 50).Select(id => Document(id, 20_000)));
                        docs.Update(Document(1, 60_000)).Should().BeTrue();
                        db.Rollback().Should().BeTrue();
                        break;
                    case "fallback": // not encodable or not smaller: the document is stored as BSON
                        var deep = new BsonDocument { ["Leaf"] = new string('x', 100) };
                        for (var i = 0; i < 70; i++) deep = new BsonDocument { ["Level"] = deep };
                        deep["_id"] = 6;
                        docs.Insert(deep);
                        docs.Insert(new BsonDocument { ["_id"] = 7, ["a"] = new BsonDocument { ["a"] = new byte[100] } });
                        docs.Delete(6).Should().BeTrue();
                        docs.Delete(7).Should().BeTrue();
                        break;
                    case "encoder":
                        Fails(() => docs.Insert(Document(7, 3000, ushort.MaxValue + 1)), "Vector has 65536 values, but a stored vector can have at most 65535.");
                        break;
                    default: // the write stops between two data blocks, with the encoded bytes partly copied
                        db.LimitSize = data.Length + 3 * Constants.PAGE_SIZE;
                        Fails(() => { if (outcome == "insert") docs.Insert(Document(7, 200_000)); else docs.Update(Document(1, 200_000)); },
                            "Database size exceeds limit of*");
                        break;
                }
                CompactDocumentBuffer.Outstanding.Should().Be(0, outcome);
            }

            using (var db = Open(data))
            {
                var actual = db.GetCollection("docs").FindAll().ToArray();
                // Text, because comparing nested byte arrays needs reflection that Native AOT does not support.
                actual.Select(d => Convert.ToBase64String(BsonSerializer.Serialize(d))).Should().Equal(
                    Enumerable.Range(1, 5).Select(id => Convert.ToBase64String(BsonSerializer.Serialize(Document(id, 3000)))), "a failed write must not change stored documents");
            }
        }
    }
}
