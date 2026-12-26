using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    public partial class GeneratedReadFilter_Tests
    {
        /// <summary>60 rows with three pages each, of which the first ones can be stored as BSON.</summary>
        private static byte[] LongRows(CompactStorageMode mode, int bsonRows = 0)
        {
            using var stream = new MemoryStream();
            void Append(CompactStorageMode storage, int first, int count)
            {
                using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, CompactStorage = storage }), ReadRecord.Mapper(true));
                db.GetCollection("records").Insert(Enumerable.Range(first, count).Select(id =>
                {
                    var document = ReadRecord.Serialize(ReadRecord.Create(id), default);
                    document["Codes"] = new BsonArray { new string('x', 20_000) };
                    return document;
                }));
                GeneratedRead_Tests.CompactStorage(db).Should().Be(storage == CompactStorageMode.Compact);
                db.Checkpoint();
            }
            if (bsonRows > 0) Append(CompactStorageMode.Legacy, 1, bsonRows);
            Append(mode, bsonRows + 1, 60 - bsonRows);
            return stream.ToArray();
        }

        /// <summary>A database with a cache so small that a scan reads its pages from the stream.</summary>
        private static LiteDatabase Open(CompactStorageMode mode, byte[] bytes, out FailingStream stream)
        {
            stream = new FailingStream();
            stream.Write(bytes, 0, bytes.Length);
            stream.Position = 0;
            var settings = new EngineSettings { DataStream = stream, CompactStorage = mode, CacheSize = 65536, TransactionPageLimit = 1 };
            return new LiteDatabase(new LiteEngine(settings), ReadRecord.Mapper(true));
        }

        [Fact]
        public void Filtered_scan_releases_its_pages()
        {
            using var db = Open(CompactStorageMode.Legacy, LongRows(CompactStorageMode.Legacy), out _);
            var most = 0;
            using var rows = db.GetGeneratedCollection<ReadRecord>("records").Find("Score >= 0").GetEnumerator();
            for (var id = 1; id <= 60; id++)
            {
                rows.MoveNext().Should().BeTrue();
                rows.Current.Id.Should().Be(id);
                foreach (var transaction in db.GetCollection("$transactions").FindAll()) most = Math.Max(most, transaction["transactionSize"].AsInt32);
            }
            most.Should().BeInRange(1, 20, "each row has three pages");
        }

        // Every read after the switch fails once. Reading the row again would work and hide the failure.
        [Theory]
        [InlineData(CompactStorageMode.Legacy, 0, false)]
        [InlineData(CompactStorageMode.Legacy, 0, true)]
        [InlineData(CompactStorageMode.Compact, 0, false)]
        [InlineData(CompactStorageMode.Compact, 0, true)]
        [InlineData(CompactStorageMode.Compact, 40, false)] // row 41 is the first that needs the schema pages
        [InlineData(CompactStorageMode.Compact, 40, true)]
        public void Read_that_fails_once_is_reported_and_stops_the_engine_like_before_the_switch(CompactStorageMode mode, int bsonRows, bool wrongChecksum)
        {
            var bytes = LongRows(mode, bsonRows);
            var actual = FailEveryRead(mode, bytes, wrongChecksum, twice: false);
            actual.Should().HaveCountGreaterThan(60).And.NotContain(outcome => outcome.StartsWith("not reported"));
            actual.Distinct().Should().BeEquivalentTo(FailEveryRead(mode, bytes, wrongChecksum, twice: true).Distinct());
        }

        private static List<string> FailEveryRead(CompactStorageMode mode, byte[] bytes, bool wrongChecksum, bool twice)
        {
            var outcomes = new List<string>();
            while (true)
            {
                using var db = Open(mode, bytes, out var stream);
                var query = db.GetGeneratedCollection<ReadRecord>("records").Query().Where("Score >= 0");
                if (twice) query.ForUpdate();
                using var rows = query.ToEnumerable().GetEnumerator();
                for (var row = 0; row < Probe + 2; row++) rows.MoveNext().Should().BeTrue();
                stream.WrongChecksum = wrongChecksum;
                stream.FailAfter = outcomes.Count;
                var outcome = "not reported";
                try { while (rows.MoveNext()) { } }
                catch (Exception ex) { outcome = Describe(ex); }
                if (stream.FailAfter >= 0) return outcomes; // there are not so many reads

                try { db.GetCollection("records").Count().Should().Be(60); }
                catch (Exception ex) { outcome += ", then " + ex.GetType().Name; }
                outcomes.Add(outcome);
            }
        }

        private static string Describe(Exception ex) =>
            ex.GetType().Name + "/" + (ex as LiteException)?.ErrorCode + (ex.InnerException == null ? "" : " with " + Describe(ex.InnerException));

        private sealed class FailingStream : MemoryStream
        {
            internal bool WrongChecksum;

            /// <summary>The number of reads that still work. Negative: all.</summary>
            internal int FailAfter = -1;

            public override int Read(byte[] buffer, int offset, int count)
            {
                var fails = FailAfter >= 0 && FailAfter-- == 0;
                if (fails && !WrongChecksum) throw new IOException("one failed read");
                var read = base.Read(buffer, offset, count);
                if (fails) buffer[offset + 4000] ^= 0x5a;
                return read;
            }
        }
    }
}
