using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>Damaged counters, flags, ids and dates that must neither cost another document nor stop the rebuild.</summary>
    public class Issue2953_Guards_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(255)]
        public void A_new_segment_never_takes_the_slot_of_another(byte highestIndex)
        {
            var buffer = new PageBuffer(new byte[PAGE_SIZE], 0, 1) { ShareCounter = BUFFER_WRITABLE };
            var page = new BasePage(buffer, 1, PageType.Empty);
            for (var i = 0; i < 3; i++) page.Insert(100, out _).Fill((byte)(i + 1));
            page.UpdateBuffer();
            buffer[BasePage.P_HIGHEST_INDEX] = highestIndex;

            AssertRefused(buffer, 50);
        }

        [Fact]
        public void A_page_that_is_compacted_never_loses_a_segment_behind_the_highest_index()
        {
            var buffer = new PageBuffer(new byte[PAGE_SIZE], 0, 1) { ShareCounter = BUFFER_WRITABLE };
            var page = new BasePage(buffer, 1, PageType.Empty);
            for (var i = 0; i < 3; i++) page.Insert(2000, out _).Fill((byte)(i + 1));
            page.Update(0, 500);
            page.UpdateBuffer();
            buffer[BasePage.P_HIGHEST_INDEX] = 1;

            AssertRefused(buffer, 2300);
        }

        private static void AssertRefused(PageBuffer buffer, ushort length)
        {
            try
            {
                var before = buffer.ToArray();
                Issue2953_Tests.AssertDamage(Record.Exception(() => new BasePage(buffer).Insert(length, out _)));
                buffer.ToArray().Should().Equal(before);
            }
            finally
            {
                buffer.ShareCounter = 0; // its finalizer checks it
            }
        }

        [Fact]
        public void A_document_with_nearly_the_id_of_its_key_cannot_repeat_the_id_of_another()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
                db.GetCollection("a").Insert(new[] { new BsonDocument { ["_id"] = 1.0, ["n"] = 1 }, new BsonDocument { ["_id"] = 1.0000000000005, ["n"] = 2 } }), Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).Single();
            var row = page.Slice(page.ReadUInt16(BasePage.CalcPositionAddr(1)), page.ReadUInt16(BasePage.CalcLengthAddr(1)));
            row.ReadDouble(DataBlock.P_BUFFER + 4 + 5).Should().Be(1.0000000000005);
            row.Write(1.0, DataBlock.P_BUFFER + 4 + 5);
            row[DataBlock.P_EXTEND] = 1; // only the primary key finds it
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);

            db.GetCollection("a").FindAll().Single()["n"].AsInt32.Should().Be(1);
            db.GetCollection("_rebuild_errors").FindAll().Should().Contain(x => x["message"].AsString.Contains("another document has its _id"));
        }

        [Fact]
        public void A_document_whose_own_id_is_too_long_does_not_stop_the_rebuild()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                // A null and a missing field are equal keys, so only the key of the second document is short
                var id = new BsonDocument { ["a"] = 1 };
                var rows = db.GetCollection("a");
                rows.Insert(new BsonDocument { ["_id"] = id });
                rows.Insert(new BsonDocument { ["_id"] = new BsonDocument { ["a"] = 2 }, ["x"] = new string('x', 1100) });
            }, Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).Single();
            var row = page.Slice(page.ReadUInt16(BasePage.CalcPositionAddr(1)), page.ReadUInt16(BasePage.CalcLengthAddr(1)));
            var content = new BsonDocument { ["a"] = 2, [new string('n', 1068)] = BsonValue.Null };
            var document = new BsonDocument { ["_id"] = content };
            var written = BsonSerializer.Serialize(document);
            var space = row.Count - DataBlock.P_BUFFER;
            written.Length.Should().BeLessThanOrEqualTo(space);
            Buffer.BlockCopy(written, 0, row.Array, row.Offset + DataBlock.P_BUFFER, written.Length);
            row[DataBlock.P_EXTEND] = 1; // only the primary key finds it
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);

            db.GetCollection("a").Count().Should().Be(1);
            db.GetCollection("_rebuild_errors").FindAll().Should().Contain(x => x["message"].AsString.Contains("Invalid _id value of "));
        }

        [Fact]
        public void A_document_that_only_the_primary_key_finds_is_not_reported_as_an_unused_block()
        {
            Rebuild(source => source.RowBytes(23)[DataBlock.P_EXTEND] = 1, (db, errors) =>
            {
                db.GetCollection(Rows).FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, DamagedLegacyFile.RowCount));
                errors.Should().NotContain(x => x.Contains("belongs to no document"));
            });
        }

        [Fact]
        public void A_document_without_an_id_in_the_primary_key_does_not_stop_the_rebuild()
        {
            Rebuild(source =>
            {
                var node = source.NodeBytes("_id", 23);
                var row = source.RowBytes(23);
                node[DamagedLegacyFile.KeyPosition(node)] = (byte)BsonType.Null;
                row[DataBlock.P_EXTEND] = 1;
                row[DamagedLegacyFile.Find(row, "_id") + 2] = (byte)'x';
            }, (db, errors) =>
            {
                db.GetCollection(Rows).FindAll().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, DamagedLegacyFile.RowCount).Where(x => x != 23));
                errors.Should().Contain(x => x.Contains("Invalid _id value"));
            });
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(0)]
        [InlineData(long.MaxValue)]
        public void An_impossible_creation_time_does_not_make_the_log_a_foreign_one(long ticks)
        {
            // Only the log has this commit
            var log = Header(0);
            new BufferSlice(log, 0, PAGE_SIZE).Write(77, EnginePragmas.P_USER_VERSION);

            Rebuild(source => source.Header.Write(ticks, HeaderPage.P_CREATION_TIME), (db, errors) =>
            {
                db.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
                db.UserVersion.Should().Be(77);
            }, log);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_log_with_another_impossible_creation_time_is_refused_and_changes_nothing(bool inLog)
        {
            // The log can belong to another database: then its pages must not replace these
            var source = new DamagedLegacyFile();
            var log = Header(0);
            (inLog ? new BufferSlice(log, 0, PAGE_SIZE) : source.Header).Write(-1L, HeaderPage.P_CREATION_TIME);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, null);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);

            for (var i = 0; i < 2; i++)
            {
                var error = Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true).Dispose());

                error.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
                File.ReadAllBytes(file.Filename).Should().Equal(source.Bytes);
                File.Exists(backup.Name).Should().BeFalse();
            }
        }

        [Theory]
        [InlineData(BasePage.P_PAGE_ID)]
        [InlineData(BasePage.P_PAGE_TYPE)]
        public void The_log_of_another_database_is_refused_beside_a_damaged_header(int position)
        {
            var source = new DamagedLegacyFile();
            source.Header[position] = 77;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, null);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), Header(TimeSpan.TicksPerDay));

            var error = Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true).Dispose());

            error.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
            File.ReadAllBytes(file.Filename).Should().Equal(source.Bytes);
            File.Exists(backup.Name).Should().BeFalse();
        }

        /// <summary>A commit with the header of the sample file, created that much later.</summary>
        private static byte[] Header(long later)
        {
            var bytes = new DamagedLegacyFile().Header.ToArray();
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            page.Write(page.ReadInt64(HeaderPage.P_CREATION_TIME) + later, HeaderPage.P_CREATION_TIME);
            page.Write(1u, BasePage.P_TRANSACTION_ID);
            bytes[BasePage.P_IS_CONFIRMED] = 1;
            return bytes;
        }

        private static void Rebuild(Action<DamagedLegacyFile> damage, Action<LiteDatabase, string[]> verify, byte[] log = null)
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            damage(source);
            source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            source.Save(file.Filename, null);
            if (log != null) File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            verify(db, db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray());
        }
    }
}
