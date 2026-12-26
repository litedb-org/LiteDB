#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;
using static LiteDB.Tests.InterruptedWait;

namespace LiteDB.Tests.Engine
{
    /// <summary>Faults that the fault test of Shared mode found with Shared One File=false.</summary>
    [Collection("DirectProcessHost")]
    public class SharedLeaseFileFaults_Tests : IDisposable
    {
        private readonly TempFile _file = new TempFile();

        public SharedLeaseFileFaults_Tests()
        {
            using var db = this.Open();
            db.GetCollection("docs").InsertBulk(Enumerable.Range(1, 500).Select(id => new BsonDocument { ["_id"] = id }));
        }

        public void Dispose() => _file.Dispose();

        private LiteDatabase Open() => new LiteDatabase("Filename=" + _file.Filename + ";Connection=Shared;Shared One File=false");

        /// <summary>The first timer of a process starts a thread. Without file handles that fails, and it broke every later read.</summary>
        [Fact]
        public void Reads_go_on_when_the_cleanup_timer_cannot_start()
        {
            var reaping = SharedReaderCleanup.Reaping;
            SharedReaderCleanup.Reaping = false;
            var tried = 0;
            SharedReaderCleanup.BeforeReaperStart = () => { tried++; throw new IOException("Too many open files"); };
            try
            {
                using var db = this.Open();
                for (var i = 1; i <= 2; i++)
                {
                    db.GetCollection("docs").Query().ToEnumerable().Count().Should().Be(500);
                    tried.Should().Be(i, "the next reader tries again");
                }
                SharedReaderCleanup.BeforeReaperStart = null;
                db.GetCollection("docs").Query().ToEnumerable().Count().Should().Be(500);
                SharedReaderCleanup.Reaping.Should().BeTrue();
            }
            finally
            {
                SharedReaderCleanup.BeforeReaperStart = null;
                SharedReaderCleanup.Reaping |= reaping;
            }
        }

        [Fact]
        public void A_connection_that_only_reads_waits_as_long_as_the_database_says()
        {
            using var writer = this.Open();
            writer.Timeout = TimeSpan.FromSeconds(1);
            using var reader = this.Open();
            reader.GetCollection("docs").Count().Should().Be(500);
            writer.BeginTrans().Should().BeTrue();
            try
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1000 });
                var clock = Stopwatch.StartNew();
                Outcome(() => reader.GetCollection("docs").Count())
                    .Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
                clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15), "the default is 60 seconds");
            }
            finally { writer.Rollback(); }
        }
    }
}
#endif
