using System;
using System.IO;
using System.Runtime.InteropServices;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The name of the log is four characters longer than the one of the data file. With a name that fits only the data
    /// file the open succeeded, and the first write failed and stopped the engine.
    /// </summary>
    public class LogNameLength_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-name-" + Guid.NewGuid().ToString("N"));

        public LogNameLength_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose() => Directory.Delete(_directory, true);

        [Theory]
        [InlineData(252)]
        [InlineData(255)]
        public void A_new_database_whose_log_name_is_too_long_is_refused_and_stays_empty(int length)
        {
            // 255 is the limit of one name; on Windows the length of the whole path decides
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            var file = this.Name(length);

            Action open = () => { using var db = new LiteDatabase(file); };

            open.Should().Throw<PathTooLongException>().WithMessage("*log file is too long*");
            // admission takes the lock on an empty file before the engine starts
            new FileInfo(file).Length.Should().Be(0);
        }

        [Fact]
        public void The_longest_name_that_leaves_room_for_the_log_works()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            var file = this.Name(251);

            using (var db = new LiteDatabase(file)) db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1 });
            using (var db = new LiteDatabase(file)) db.GetCollection("c").Count().Should().Be(1);
        }

        // Windows: the whole path counts, and .NET Framework ends at 259 characters.
        [Theory]
        [InlineData(250)]
        [InlineData(255)]
        [InlineData(256)]
        [InlineData(259)]
        public void A_database_on_Windows_that_opens_can_be_written(int length)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            var file = this.Name(length - _directory.Length - 1);
            file.Length.Should().Be(length);
            LiteDatabase db;
            try { db = new LiteDatabase(file); }
            catch (PathTooLongException)
            {
                length.Should().BeGreaterThan(255);
                return;
            }

            using (db) db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1 });
        }

        private string Name(int length) => Path.Combine(_directory, new string('n', length - 3) + ".db");
    }
}
