using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Files that change their names, or get another owner, while an engine has them open.
    public partial class ForeignWal_Tests
    {
        private static bool Windows => System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
            System.Runtime.InteropServices.OSPlatform.Windows);

        [Theory]
        [InlineData("write")]
        [InlineData("first vector")]
        [InlineData("rebuild")]
        [InlineData("close")]
        public void Database_created_in_the_emptied_log_is_not_overwritten(string next)
        {
            using var files = new Pair(null);
            byte[] other;
            using (var db = files.Database("direct"))
            {
                Write(db, 1);
                db.Checkpoint();
                new FileInfo(files.LogName).Length.Should().Be(0);
                // Windows refuses this: the engine still has the log open for writing.
                try { using var beside = new LiteDatabase(files.LogName); beside.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 }); }
                catch (IOException) when (Windows) { return; }
                other = Pair.Read(files.LogName);
                other.Length.Should().BeGreaterThan(PAGE_SIZE);
                Action work = next switch
                {
                    "write" => () => Write(db, 2),
                    // The new file format goes into the header, which is saved in the log before that.
                    "first vector" => () => db.GetCollection("vectors").Insert(new BsonDocument { ["v"] = new BsonVector(new[] { 1f, 2f }) }),
                    "rebuild" => () => db.Rebuild(),
                    _ => null
                };
                for (var i = 0; work != null && i < 2; i++)
                    work.Should().Throw<Exception>().Which.ToString().Should().Contain("was put beside it while it was open");
            }
            Pair.Read(files.LogName).Should().Equal(other, "it is the other database");
            File.Move(files.LogName, files.Filename + ".other");
            files.Values("direct").Should().Equal(Enumerable.Repeat(1, Documents));
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Rebuild_does_not_move_a_log_away_that_was_put_beside_the_open_database(string password)
        {
            var wal = Crash(password, 7).Wal;
            using var files = new Pair(password);
            files.Install(Crash(password, 1, checkpoint: true).Data, new byte[0]);
            using (var db = files.Database("direct"))
            {
                db.GetCollection("docs").Count().Should().Be(Documents);
                File.WriteAllBytes(files.LogName, wal);
                for (var i = 0; i < 2; i++)
                    FluentActions.Invoking(() => db.Rebuild()).Should().Throw<LiteException>().Which.Message.Should().Contain("Cannot rebuild this database")
                        .And.Contain("was put beside it while it was open");
                Pair.Read(files.LogName).Should().Equal(wal);
                // Nothing was closed or written, so the engine goes on once the log is gone.
                File.Delete(files.LogName);
                db.Rebuild();
                Write(db, 2);
            }
            files.Values("direct").Should().Equal(Enumerable.Repeat(2, Documents));
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData(null, false)]
        [InlineData("wal-secret", true)]
        [InlineData("wal-secret", false)]
        public void Closing_leaves_the_empty_log_of_a_database_that_took_the_name(string password, bool written)
        {
            if (Windows) return; // an open file keeps its name
            using var files = new Pair(password);
            files.Install(Crash(password, 1, checkpoint: true).Data, new byte[0]);
            var moved = files.Filename + ".moved";
            using (var db = files.Database("direct"))
            {
                if (written)
                {
                    Write(db, 2);
                    db.Checkpoint();
                    File.Move(files.LogName, moved + "-log");
                }
                else db.GetCollection("docs").Count().Should().Be(Documents);
                File.Move(files.Filename, moved);
                // What another process leaves while it is open and has just made a checkpoint.
                File.WriteAllBytes(files.Filename, Crash(password, 3, checkpoint: true).Data);
                File.WriteAllBytes(files.LogName, new byte[0]);
            }
            File.Exists(files.LogName).Should().BeTrue("the other process writes its next commits to it");
            files.Values("direct").Should().Equal(Enumerable.Repeat(3, Documents));
            files.AssertNoExtraFilesBut(moved, moved + "-log");
        }

        [Theory]
        [InlineData(":memory:", null)]
        [InlineData(":memory:", "wal-secret")]
        [InlineData(":temp:", "wal-secret")]
        [InlineData("stream", null)]
        [InlineData("stream", "wal-secret")]
        [InlineData("streams", "wal-secret")]
        public void Closing_a_database_without_files_reports_no_failure(string kind, string password)
        {
            // Close returns what CloseFailed reports.
            var settings = new EngineSettings { Password = password };
            if (kind[0] == ':') settings.Filename = kind;
            else settings.DataStream = new MemoryStream();
            if (kind == "streams") settings.LogStream = new MemoryStream();
            var engine = new LiteEngine(settings);
            engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            engine.Close().Should().BeEmpty();
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Opening_reads_the_trailers_of_its_own_log_once(string password)
        {
            // A Shared connection opens an engine for its first read after a write.
            var (data, wal) = Crash(password, 1);
            using var log = new ReadingStream(wal);
            using var engine = new LiteEngine(Settings(new MemoryStream(data), log, password, 4));
            // That is recovery. The first frame also names the generation, and the footer of a checkpoint would be in the last three.
            var trailers = log.Trailers(Preamble(password));
            trailers.Count.Should().BeGreaterThan(5);
            trailers.Where(x => x.Key > 0 && x.Key < trailers.Count - 3).Should().OnlyContain(x => x.Value == 1);
        }

        /// <summary>Counts for every frame of a log how often the last bytes of its trailer were read.</summary>
        private sealed class ReadingStream : MemoryStream
        {
            private readonly List<(long Start, long End)> _reads = new List<(long, long)>();
            internal ReadingStream(byte[] content) { this.Write(content, 0, content.Length); this.Position = 0; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                var start = this.Position;
                var read = base.Read(buffer, offset, count);
                _reads.Add((start, start + read));
                return read;
            }
            internal Dictionary<long, int> Trailers(int preamble) => Enumerable.Range(0, (int)(this.Length - preamble) / WalChecksum.FrameSize)
                .ToDictionary(x => (long)x, x => _reads.Count(read => read.Start < preamble + (x + 1L) * WalChecksum.FrameSize &&
                    read.End >= preamble + (x + 1L) * WalChecksum.FrameSize));
        }

        [Theory]
        [InlineData("commits")]
        [InlineData("encrypted")]
        [InlineData("database")]
        public void Upgrade_of_a_v4_file_does_not_move_a_log_away(string kind)
        {
            var v4 = File.ReadAllBytes("../../../Resources/v4.db");
            var beside = Crash(kind == "encrypted" ? "another" : null, 7, checkpoint: kind == "database");
            using var files = new Pair(null);
            files.Install(v4, kind == "database" ? beside.Data : beside.Wal);
            LiteDatabase Upgrade() => new LiteDatabase(new ConnectionString { Filename = files.Filename, Upgrade = true });
            for (var i = 0; i < 2; i++)
            {
                FluentActions.Invoking(() => Upgrade().Dispose()).Should().Throw<LiteException>().Which.Message.Should()
                    .Contain("Cannot upgrade this database").And.Contain("'test-log.db'");
                files.AssertUnchanged();
                Directory.GetFiles(Path.GetDirectoryName(files.Filename)).Should().HaveCount(2);
            }
            // Without commits it is in nobody's way.
            files.Install(v4, new byte[100]);
            using var db = Upgrade();
            db.GetCollection("col1").Count().Should().Be(3);
        }
    }
}
