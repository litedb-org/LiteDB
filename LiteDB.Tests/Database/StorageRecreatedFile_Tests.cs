using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// A file that is deleted and stored again is another version, also within one tick of the clock.
    /// </summary>
    public class StorageRecreatedFile_Tests
    {
        private static byte[] Filled(int length, byte value) => Enumerable.Repeat(value, length).ToArray();

        [Fact]
        public void A_file_stored_again_after_its_deletion_has_a_later_date()
        {
            using var db = new LiteDatabase(":memory:");
            var previous = DateTime.MinValue;
            db.BeginTrans(); // without commits, a round fits into one millisecond or tick
            for (var i = 0; i < 300; i++)
            {
                db.FileStorage.Upload("file", "a.bin", new MemoryStream(Filled(1, 1)));
                var date = db.FileStorage.FindById("file").UploadDate.ToUniversalTime();
                date.Should().BeAfter(previous);
                previous = date;
                db.FileStorage.Delete("file").Should().BeTrue();
            }
            previous.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        }

        [Fact]
        public void A_reader_does_not_mix_a_file_with_the_one_stored_after_its_deletion()
        {
            // Two chunks of one byte: the reader loads the first when it is opened, and the second later.
            static void store(ILiteDatabase db, byte value)
            {
                using var writer = db.FileStorage.OpenWrite("file", "a.bin");
                for (var i = 0; i < 2; i++)
                {
                    writer.WriteByte(value);
                    writer.Flush();
                }
            }
            using var db = new LiteDatabase(":memory:");
            for (var i = 0; i < 500; i++)
            {
                db.BeginTrans(); // without commits in between, a round fits into one millisecond or tick
                store(db, 1);
                using var reader = db.FileStorage.OpenRead("file");
                db.FileStorage.Delete("file").Should().BeTrue();
                store(db, 2);
                reader.Invoking(x => x.CopyTo(Stream.Null)).Should().Throw<LiteException>("the file of round {0} was replaced", i)
                    .Which.ErrorCode.Should().Be(LiteException.INVALID_FORMAT);
                db.Rollback();
            }
        }

        [Fact]
        public void Dates_differ_while_the_clock_stands_still_and_follow_a_clock_that_was_set_back()
        {
            var dates = new StorageDates();
            var now = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            dates.Next(null, now.AddTicks(5)).Should().Be(now);
            dates.Next(null, now).Should().Be(now.AddMilliseconds(1), "the file before can be deleted");
            dates.Next(now.AddMilliseconds(1), now).Should().Be(now.AddMilliseconds(2));
            dates.Next(now.AddMilliseconds(9), now).Should().Be(now.AddMilliseconds(10), "another process can have stored it");
            dates.Next(null, now).Should().Be(now.AddMilliseconds(11));
            dates.Next(now.AddYears(50), now).Should().Be(now.AddYears(50).AddMilliseconds(1));
            dates.Next(null, now).Should().Be(now.AddMilliseconds(12), "the date of one file does not move the others");
            dates.Next(null, now.AddHours(-1)).Should().Be(now.AddHours(-1));
        }

        [Fact]
        public void A_date_in_the_future_does_not_move_the_dates_of_other_files()
        {
            using var db = new LiteDatabase(":memory:");
            db.FileStorage.Upload("file", "a.bin", new MemoryStream(Filled(1, 1)));
            var files = db.GetCollection("_files");
            var record = files.FindById("file");
            var future = new DateTime(DateTime.UtcNow.Year + 50, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            record["uploadDate"] = future;
            files.Update(record);

            db.FileStorage.Upload("file", "a.bin", new MemoryStream(Filled(1, 2)));
            db.FileStorage.FindById("file").UploadDate.ToUniversalTime().Should().Be(future.AddMilliseconds(1));
            db.FileStorage.Upload("other", "a.bin", new MemoryStream(Filled(1, 2)));
            db.FileStorage.FindById("other").UploadDate.ToUniversalTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        }
    }
}
