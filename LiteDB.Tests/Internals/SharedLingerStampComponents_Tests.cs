#if NET8_0_OR_GREATER
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Each comparison of the idle stamp, at each place it is applied (reuse in Attach, and the
    /// drain), on its own. Field tests change exactly one field of the probe the validation sees;
    /// the remaining tests change the real files or the mapped content words.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerStampComponents_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-stamp-" + Guid.NewGuid().ToString("N"));
        private readonly ConcurrentQueue<string> _stages = new ConcurrentQueue<string>();
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedLingerStampComponents_Tests()
        {
            Directory.CreateDirectory(_directory);
            SharedMemoryFinalClose.FinalCloseStage = _stages.Enqueue;
        }

        private static SharedEngine Engine(LiteDatabase db) => (SharedEngine)typeof(LiteDatabase)
            .GetField("_engine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(db);

        private ConnectionString Connection(int linger) => new ConnectionString
        { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = linger };

        private static string[] Docs(LiteDatabase db) => db.GetCollection("docs").FindAll()
            .Select(doc => doc["_id"].AsInt32 + "=" + doc["value"].AsString).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        /// <summary>Row 1 with a payload that puts data pages beyond the first 16 KiB; then an idle read.</summary>
        private SharedMemoryReaderTable SeedAndLinger()
        {
            using (var db = new LiteDatabase(Connection(0)))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "saved" });
                db.GetCollection("payload").Insert(new BsonDocument { ["_id"] = 1, ["data"] = new string('p', 20000) });
            }
            new FileInfo(Filename).Length.Should().BeGreaterThan(2 * 8192);
            using var reader = new LiteDatabase(Connection(60000));
            Docs(reader).Should().Equal("1=saved");
            var table = Engine(reader).MappedReaderTable;
            while (_stages.TryDequeue(out _)) { }
            return table;
        }

        [OneFileFact]
        public void Write_beyond_the_header_that_keeps_size_and_restores_mtime_is_not_reused()
        {
            var table = SeedAndLinger();
            var modified = File.GetLastWriteTimeUtc(Filename);
            // Coarse change-time clocks tick every few milliseconds; step past the stamp's tick.
            Thread.Sleep(50);
            using (var stream = new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                var at = stream.Length - 1;
                stream.Position = at;
                var value = stream.ReadByte();
                stream.Position = at;
                stream.WriteByte((byte)value);
                stream.Flush(true);
            }
            File.SetLastWriteTimeUtc(Filename, modified);
            using var db = new LiteDatabase(Connection(60000));
            Engine(db).MappedReaderTable.Should().NotBeSameAs(table, "only the change time records this write");
            Docs(db).Should().Equal("1=saved");
        }

        public void Dispose()
        {
            SharedIdleStamp.IdleStampStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            LiteDatabase.ReleaseAllIdle();
            WindowsFileRelease.DeleteDirectory(_directory);
        }
    }
}
#endif
