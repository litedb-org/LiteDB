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
            var before = buffer.ToArray();

            Issue2953_Tests.AssertDamage(Record.Exception(() => new BasePage(buffer).Insert(50, out _)));

            var after = buffer.ToArray();
            buffer.ShareCounter = 0;
            after.Should().Equal(before);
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
            var before = buffer.ToArray();

            Issue2953_Tests.AssertDamage(Record.Exception(() => new BasePage(buffer).Insert(2300, out _)));

            var after = buffer.ToArray();
            buffer.ShareCounter = 0;
            after.Should().Equal(before);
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
            Rebuild(source => source.Header.Write(ticks, HeaderPage.P_CREATION_TIME),
                (db, errors) => db.GetCollection(Rows).Count().Should().Be(DamagedLegacyFile.RowCount), Header(0));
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
