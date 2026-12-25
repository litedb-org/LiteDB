using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>Storage that refuses the rebuild of computed indexes leaves the file usable; storage that fails is reported (#3191).</summary>
    public class ComputedIndexMigrationStorage_Tests
    {
        private const int CommitWithCheckpoint = 1;
        private static readonly bool Windows = Path.DirectorySeparatorChar == '\\';

        public static TheoryData<string, int> FullDiskCodes()
        {
            var data = new TheoryData<string, int>();
            foreach (var code in Windows ? new[] { 0x70, 0x27 } : new[] { 28, 122, 69 }) data.Add(null, code);
            data.Add(Password, Windows ? 0x70 : 28);
            return data;
        }

        [Theory]
        [MemberData(nameof(FullDiskCodes))]
        public void A_full_disk_postpones_the_rebuild(string password, int code)
        {
            using var file = Create(password, count: 40);
            using var data = Failing(file);
            using var log = new FailingStream { WriteError = code };
            using (var db = Open(data, log, password))
            {
                Verify(db, 40);
                Pending(db).Should().BeTrue();
            }
            log.Failures.Should().BeGreaterThan(0);
            log.WriteError = 0;
            using (var db = Open(data, log, password))
            {
                Verify(db, 40);
                Pending(db).Should().BeFalse();
            }
        }

        [Theory]
        [InlineData(null, "log write")]
        [InlineData(null, "log sync")]
        [InlineData(null, "data sync")]
        [InlineData(Password, "log sync")]
        [InlineData(Password, "data sync")]
        public void A_failing_device_or_sync_is_not_hidden(string password, string failure)
        {
            using var file = Create(password, count: 40);
            // The checkpoint of the rebuild's own commit syncs the data file.
            if (failure == "data sync")
                IndexMigrationFixtures.Rewrite(file.Filename, password, header =>
                    Array.Copy(BitConverter.GetBytes(CommitWithCheckpoint), 0, header, EnginePragmas.P_CHECKPOINT, 4));
            using var data = Failing(file);
            using var log = new FailingStream();
            // A sync that reports a full disk is still a failed sync.
            var full = Windows ? 0x70 : 28;
            if (failure == "log write") log.WriteError = Windows ? 0x45D : 5;
            else if (failure == "log sync") log.SyncError = full;
            else data.SyncError = full;

            Action open = () => Open(data, log, password).Dispose();
            open.Should().Throw<IOException>();
            data.SyncError = log.WriteError = log.SyncError = 0;
            using var db = Open(data, log, password);
            Verify(db, 40);
            Pending(db).Should().BeFalse();
        }

        [Fact]
        public void A_log_that_cannot_be_created_postpones_the_rebuild()
        {
            using var file = Create();
            var log = FileHelper.GetLogFile(file.Filename);
            // Refused like in a folder where the user may not create files.
            Directory.CreateDirectory(log);
            try
            {
                using var db = new LiteDatabase(file.Filename);
                Verify(db);
                Pending(db).Should().BeTrue();
            }
            finally { Directory.Delete(log); }
            using var again = new LiteDatabase(file.Filename);
            Verify(again);
            Pending(again).Should().BeFalse();
        }

        [Theory]
        [InlineData(null, 0)]
        [InlineData(Password, 0)]
        [InlineData(null, Constants.PAGE_SIZE)]
        public void A_stream_that_cannot_grow_keeps_its_contents(string password, int spare)
        {
            // Only one key per document is stored, but each document now gives many.
            using var file = Create(password, engine =>
            {
                BsonDocument Document(int i, int names) => new BsonDocument
                    { ["_id"] = i, ["Names"] = new BsonArray(Enumerable.Range(1, names).Select(n => (BsonValue)("n" + i + "-" + n))) };
                engine.Insert("rows", Enumerable.Range(1, 200).Select(i => Document(i, 1)), BsonAutoId.Int32);
                engine.EnsureIndex("rows", "upper", "MAP($.Names[*] => UPPER(@))", false);
                for (var i = 1; i <= 200; i++) ReplaceDocument(engine, "rows", Document(i, 20));
            });
            var before = Bytes(file.Filename);
            var array = before.Concat(new byte[spare]).ToArray();
            using (var stream = new MemoryStream(array, 0, array.Length, true, true))
            {
                stream.SetLength(before.Length);
                using var db = Open(stream, null, password);
                Pending(db).Should().BeTrue();
                db.GetCollection("rows").Count("MAP($.Names[*] => UPPER(@)) ANY = 'N7-20'").Should().Be(1);
            }
            array.Take(before.Length).SequenceEqual(before).Should().BeTrue();

            using (var stream = ChecksumTestFiles.Copy(before))
            using (var db = Open(stream, null, password))
            {
                Pending(db).Should().BeFalse();
                db.GetCollection("rows").Count("MAP($.Names[*] => UPPER(@)) ANY = 'N7-20'").Should().Be(1);
            }
        }

        [Fact]
        public void A_checkpoint_that_fails_without_a_log_stream_is_not_hidden()
        {
            // The log of this engine is in memory only, so opening again could not repeat the checkpoint.
            using var file = Create();
            using var data = Failing(file);
            data.WriteError = Windows ? 0x70 : 28;
            Action open = () => new LiteEngine(new EngineSettings { DataStream = data, CheckpointEachCommit = true }).Dispose();
            open.Should().Throw<IOException>();
        }

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void A_log_stream_that_cannot_grow_postpones_the_rebuild(string password)
        {
            using var file = Create(password, count: 40);
            using var data = Failing(file);
            using var log = new MemoryStream(new byte[3 * Constants.PAGE_SIZE], 0, 3 * Constants.PAGE_SIZE, true, true);
            log.SetLength(0);
            using var db = Open(data, log, password);
            Verify(db, 40);
            Pending(db).Should().BeTrue();
        }

        [Fact]
        public void A_stream_that_cannot_be_written_is_not_rebuilt()
        {
            using var file = Create();
            using var data = new MemoryStream(File.ReadAllBytes(file.Filename), false);
            using var log = new MemoryStream();
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log }));
            Verify(db);
            Pending(db).Should().BeTrue();
            log.Length.Should().Be(0);
        }

        [Fact]
        public void A_read_only_volume_is_told_apart_from_a_failing_device()
        {
            WriteFailure.IsNotPermitted(new UnauthorizedAccessException()).Should().BeTrue();
            WriteFailure.IsNotPermitted(Error(Windows ? 19 : 30)).Should().BeTrue();
            WriteFailure.IsNotPermitted(Error(Windows ? 0x45D : 5)).Should().BeFalse();
            WriteFailure.IsNotPermitted(new InvalidOperationException()).Should().BeFalse();
        }

        private static LiteDatabase Open(Stream data, Stream log, string password) =>
            new LiteDatabase(new LiteEngine(ComputedIndexMigrationFaults_Tests.Settings(data, log, password)));

        private static FailingStream Failing(TempFile file)
        {
            var stream = new FailingStream();
            var bytes = File.ReadAllBytes(file.Filename);
            stream.Write(bytes, 0, bytes.Length);
            stream.Position = 0;
            return stream;
        }

        private static IOException Error(int code) =>
            new IOException("Injected storage failure", Windows ? unchecked((int)0x80070000) | code : code);

        private sealed class FailingStream : MemoryStream, IDurableStream
        {
            internal int WriteError, SyncError, Failures;

            public override void Write(byte[] buffer, int offset, int count)
            {
                this.Fail(WriteError);
                base.Write(buffer, offset, count);
            }

            public void FlushToDisk() => this.Fail(SyncError);

            private void Fail(int code)
            {
                if (code == 0) return;
                Failures++;
                throw Error(code);
            }
        }
    }
}
