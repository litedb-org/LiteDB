using System.IO;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    /// <summary>
    /// CHECKPOINT = 0 means no checkpoint at Dispose, because the log file keeps the commits. Without a log
    /// stream the log is in memory, and a clean Dispose silently lost every commit since the last checkpoint.
    /// </summary>
    public class StreamWithoutCloseCheckpoint_Tests
    {
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("secret", false)]
        [InlineData("secret", true)]
        public void Dispose_keeps_the_commits_of_a_stream_without_a_log_stream(string password, bool stored)
        {
            using var data = new MemoryStream();
            using (var db = Open(data, null, password))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                if (stored) db.CheckpointSize = 0;
                db.Checkpoint();
            }
            using (var db = Open(data, null, password))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            }
            using (var db = Open(data, null, password))
            {
                db.GetCollection("rows").Count().Should().Be(2);
                db.CheckpointSize.Should().Be(0);
            }
        }

        [Fact]
        public void Dispose_leaves_the_commits_in_the_log_stream()
        {
            using var data = new MemoryStream();
            using var log = new MemoryStream();
            byte[] before;
            using (var db = Open(data, log, null))
            {
                db.CheckpointSize = 0;
                db.Checkpoint();
                before = data.ToArray();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            }
            data.ToArray().Should().Equal(before);
            log.Length.Should().BePositive();
            using (var db = Open(data, log, null)) db.GetCollection("rows").Count().Should().Be(1);
        }

        private static LiteDatabase Open(Stream data, Stream log, string password) =>
            new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log, Password = password }));
    }
}
