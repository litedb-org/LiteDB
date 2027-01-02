using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Files that a crash or a refused open left behind must not block a database that has another password now.
    /// </summary>
    public partial class PasswordLeftovers_Tests : IDisposable
    {
        private const int SortedRows = 3000;

        private readonly string _directory = Path.Combine(DatabaseFileIdentity.CanonicalPath(Path.GetTempPath()), "litedb-leftover-" + Guid.NewGuid().ToString("N"));
        private readonly string _live;

        public PasswordLeftovers_Tests()
        {
            Directory.CreateDirectory(_directory);
            _live = Path.Combine(_directory, "data.db");
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        private string LogBackup => FileHelper.GetSuffixFile(FileHelper.GetLogFile(_live), "-backup", false);

        private string Beside(string suffix) => FileHelper.GetSuffixFile(_live, suffix, false);

        private static LiteDatabase Open(string file, string password, ConnectionType connection = ConnectionType.Direct) =>
            new LiteDatabase(new ConnectionString { Filename = file, Password = password, Connection = connection });

        private static void Fill(LiteDatabase db) => db.GetCollection("big").Insert(Enumerable.Range(1, SortedRows)
            .Select(id => new BsonDocument { ["_id"] = id, ["value"] = new string((char)('0' + id % 10), 900) + id }));

        private static void VerifySort(LiteDatabase db)
        {
            var sorted = db.GetCollection("big").Query().OrderBy("value").ToEnumerable().Select(row => row["value"].AsString).ToArray();
            sorted.Should().HaveCount(SortedRows).And.Equal(sorted.OrderBy(value => value, StringComparer.Ordinal));
        }

        private static LiteDatabase Over(EngineSettings settings, ConnectionType connection) =>
            new LiteDatabase(connection == ConnectionType.Shared ? (ILiteEngine)new SharedEngine(settings) : new LiteEngine(settings));

        private static BsonDocument[] Rows(int first, int count) => Enumerable.Range(first, count)
            .Select(id => new BsonDocument { ["_id"] = id, ["value"] = new string('x', 400) }).ToArray();

        private static int[] Ids(LiteDatabase db) => db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).OrderBy(id => id).ToArray();

        [Theory]
        [InlineData(nameof(EngineSettings.LogStream))]
        [InlineData(nameof(EngineSettings.TempStream))]
        public void A_callers_stream_that_cannot_be_emptied_refuses_the_password_change(string name)
        {
            using var stream = new FixedStream();
            var settings = new EngineSettings { Filename = _live, Password = "old" };
            if (name == nameof(EngineSettings.LogStream)) settings.LogStream = stream;
            else settings.TempStream = stream;
            using var db = Over(settings, ConnectionType.Direct);
            db.GetCollection("rows").Insert(Rows(1, 5));
            db.Checkpoint();
            if (stream.Length == 0) stream.SetLength(1);
            stream.Refuse = true;
            Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "new" });
            rebuild.Should().Throw<IOException>().WithMessage("*" + name + "*No file was changed*").WithInnerException<UnauthorizedAccessException>();
            stream.Refuse = false;
            db.GetCollection("rows").Insert(Rows(6, 1));
            Ids(db).Should().Equal(1, 2, 3, 4, 5, 6);
            File.Exists(Beside("-backup")).Should().BeFalse();
        }

        private sealed class FixedStream : MemoryStream
        {
            public bool Refuse;

            public override void SetLength(long value)
            {
                if (Refuse) throw new UnauthorizedAccessException();
                base.SetLength(value);
            }
        }

        [Theory]
        [InlineData(16)]
        [InlineData(100)]
        [InlineData(5000)]
        [InlineData(8192)]
        public void A_callers_data_stream_of_another_password_is_never_emptied(int length)
        {
            using var other = new MemoryStream();
            using (var engine = new LiteEngine(new EngineSettings { DataStream = other, Password = "old" }))
                engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.ObjectId);
            foreach (var foreign in new[] { other.ToArray().Take(length).ToArray(), Enumerable.Repeat((byte)78, length).ToArray() })
            {
                using var stream = new MemoryStream();
                stream.Write(foreign, 0, length);
                Record.Exception(() => new LiteEngine(new EngineSettings { DataStream = stream, Password = "wrong" }).Dispose());
                // The creation of an encrypted file that stopped within its salt is completed, never cleared.
                stream.ToArray().Take(length).Should().Equal(foreign, "length {0}, first byte {1}", length, foreign[0]);
            }
        }

        [Theory]
        [InlineData(null, "new")]
        [InlineData("old", "new")]
        [InlineData("old", null)] // a control: plain sort pages ignore what the stream held
        public void A_callers_sort_stream_works_after_the_password_changed(string before, string after)
        {
            using var scratch = new MemoryStream();
            using var engine = new LiteEngine(new EngineSettings { Filename = _live, Password = before, TempStream = scratch });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Fill(db);
            VerifySort(db);
            scratch.Length.Should().BeGreaterThan(0, "the sort must have used the stream");
            db.Rebuild(new RebuildOptions { Password = after, RemovePassword = after == null });
            VerifySort(db);
            VerifySort(db);
        }

        [Theory]
        [InlineData(ConnectionType.Direct, true, false)]
        [InlineData(ConnectionType.Direct, true, true)]
        [InlineData(ConnectionType.Direct, false, true)]
        [InlineData(ConnectionType.Direct, false, false)]
        [InlineData(ConnectionType.Shared, true, false)]
        public void Leftovers_of_a_killed_rebuild_do_not_fail_the_next_one(ConnectionType connection, bool log, bool data)
        {
            byte[] foreignData, foreignLog;
            var other = Path.Combine(_directory, "other.db");
            using (var db = Open(other, "first"))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 666 });
                foreignData = TempFile.ReadAllBytesShared(other);
                foreignLog = TempFile.ReadAllBytesShared(FileHelper.GetLogFile(other));
                foreignLog.Length.Should().BeGreaterThan(8192);
            }
            using (var db = Open(_live, "old")) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var temp = Beside("-temp");
            var tempLog = FileHelper.GetLogFile(temp);
            if (log) File.WriteAllBytes(tempLog, foreignLog);
            if (data) File.WriteAllBytes(temp, foreignData);
            // The next free name has only a log as well.
            var secondLog = FileHelper.GetLogFile(Beside("-temp-1"));
            File.WriteAllBytes(secondLog, foreignLog);

            using (var db = Open(_live, "old", connection))
            {
                db.Rebuild(new RebuildOptions { Password = "second" });
                db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Equal(1);
            }

            // Nobody knows whose these are: a rebuild neither uses nor deletes them.
            if (log) File.ReadAllBytes(tempLog).Should().Equal(foreignLog);
            if (data) File.ReadAllBytes(temp).Should().Equal(foreignData);
            File.ReadAllBytes(secondLog).Should().Equal(foreignLog);
            File.Exists(Beside("-temp-1")).Should().BeFalse();
            File.Exists(Beside("-temp-2")).Should().BeFalse("the replacement was installed");
            using (var db = Open(_live, "second", connection))
                db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Equal(1);
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void The_marker_of_a_temporary_name_does_not_block_a_rebuild(ConnectionType connection)
        {
            // The marker that a rebuild of a database named live-temp.db left behind, without that database.
            var marker = RebuildRecovery.GetMarkerFilename(Beside("-temp"));
            File.WriteAllText(marker, "not ours");
            using (var db = Open(_live, "old", connection))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                db.Rebuild(new RebuildOptions { Password = "second" });
                db.GetCollection("rows").Count().Should().Be(1);
            }
            File.ReadAllText(marker).Should().Be("not ours");
            using (var db = Open(_live, "second", connection)) db.GetCollection("rows").Count().Should().Be(1);
        }

        [Theory]
        [InlineData("old", 1 << 20, LiteException.INITIALSIZE_CRYPTO_NOT_SUPPORTED, ConnectionType.Direct)]
        [InlineData("old", 1 << 20, LiteException.INITIALSIZE_CRYPTO_NOT_SUPPORTED, ConnectionType.Shared)]
        [InlineData(null, 5000, LiteException.INVALID_INITIALSIZE, ConnectionType.Direct)]
        [InlineData(null, 5000, LiteException.INVALID_INITIALSIZE, ConnectionType.Shared)]
        public void A_refused_creation_leaves_nothing_that_blocks_the_next_one(string password, int size, int error, ConnectionType connection)
        {
            Action create = () =>
            {
                using var refused = new LiteDatabase(new ConnectionString
                {
                    Filename = _live, Password = password, InitialSize = size, Connection = connection
                });
                refused.GetCollection("rows").Count();
            };
            create.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(error);
            if (File.Exists(_live)) new FileInfo(_live).Length.Should().Be(0);
            LiteDatabase.ReleaseAllIdle();

            using (var db = Open(_live, "another", connection)) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            using (var db = Open(_live, "another")) db.GetCollection("rows").Count().Should().Be(1);
        }

        [Fact]
        public void An_initial_size_does_not_matter_for_an_existing_encrypted_file()
        {
            using (var db = Open(_live, "old")) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            using (var db = new LiteDatabase(new ConnectionString { Filename = _live, Password = "old", InitialSize = 1 << 20 }))
                db.GetCollection("rows").Count().Should().Be(1);
        }

        [Theory]
        [InlineData(0, 1, LiteException.NOT_ENCRYPTED)]      // the marker
        [InlineData(5, 4, LiteException.INVALID_PASSWORD)]   // the salt
        [InlineData(40, 4, LiteException.INVALID_PASSWORD)]  // the password check
        public void Damage_in_the_first_page_of_the_log_names_the_log(int position, int flip, int error)
        {
            byte[] data, log;
            using (var db = Open(_live, "old"))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                data = TempFile.ReadAllBytesShared(_live);
                log = TempFile.ReadAllBytesShared(FileHelper.GetLogFile(_live));
            }
            var intact = (byte[])log.Clone();
            log[position] ^= (byte)flip;
            File.WriteAllBytes(_live, data);
            File.WriteAllBytes(FileHelper.GetLogFile(_live), log);

            Action open = () => Open(_live, "old").Dispose();
            var failure = open.Should().Throw<LiteException>().Which;
            failure.ErrorCode.Should().Be(error);
            failure.Message.Should().Contain("the log file '" + Path.GetFileName(FileHelper.GetLogFile(_live)) + "'");
            Action wrong = () => Open(_live, "wrong").Dispose();
            wrong.Should().Throw<LiteException>().Which.Message.Should().NotContain("log", "here the data file refuses the password");

            File.ReadAllBytes(_live).Should().Equal(data);
            File.ReadAllBytes(FileHelper.GetLogFile(_live)).Should().Equal(log);
            File.WriteAllBytes(FileHelper.GetLogFile(_live), intact);
            using (var db = Open(_live, "old")) db.GetCollection("rows").Count().Should().Be(2);
        }

        [Fact]
        public void A_foreign_log_of_one_page_is_kept_and_refused()
        {
            using (var db = Open(_live, "old")) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var log = FileHelper.GetLogFile(_live);
            var foreign = Enumerable.Repeat((byte)7, 8192).ToArray();
            File.WriteAllBytes(log, foreign);
            for (var i = 0; i < 2; i++)
            {
                Action open = () => Open(_live, "old").Dispose();
                open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
                File.ReadAllBytes(log).Should().Equal(foreign);
            }
            File.Move(log, log + ".moved");
            using (var db = Open(_live, "old")) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
            using (var db = Open(_live, "old")) db.GetCollection("rows").Count().Should().Be(2);
        }

        [Theory]
        [InlineData(100)]
        [InlineData(8191)]
        [InlineData(9000)]
        [InlineData(16383)]
        [InlineData(16384)]
        public void A_foreign_log_with_content_is_named_and_kept(int length)
        {
            using (var db = Open(_live, "old")) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var log = FileHelper.GetLogFile(_live);
            var foreign = Enumerable.Repeat((byte)7, length).ToArray();
            File.WriteAllBytes(log, foreign);
            Action open = () => Open(_live, "old").Dispose();
            var failure = open.Should().Throw<LiteException>().Which;
            failure.ErrorCode.Should().Be(length < 8192 ? LiteException.INVALID_DATABASE : LiteException.NOT_ENCRYPTED);
            failure.Message.Should().Contain("the log file '" + Path.GetFileName(log) + "'");
            File.ReadAllBytes(log).Should().Equal(foreign);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(100)]
        public void A_callers_log_stream_of_another_password_is_named(int length)
        {
            byte[] Log(string password, out byte[] data)
            {
                var dataStream = new MemoryStream();
                var logStream = new MemoryStream();
                var engine = new LiteEngine(new EngineSettings { DataStream = dataStream, LogStream = logStream, Password = password });
                engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.ObjectId);
                data = dataStream.ToArray();
                var bytes = logStream.ToArray();
                engine.Dispose();
                return bytes;
            }
            Log("new", out var live);
            var log = length == 0 ? Log("old", out _) : Enumerable.Repeat((byte)7, length).ToArray();
            log.Length.Should().BeGreaterThan(0);
            var stream = new MemoryStream();
            stream.Write(log, 0, log.Length);
            var source = new MemoryStream();
            source.Write(live, 0, live.Length);

            Action open = () => new LiteEngine(new EngineSettings { DataStream = source, LogStream = stream, Password = "new" }).Dispose();
            var failure = open.Should().Throw<LiteException>().Which;
            failure.ErrorCode.Should().Be(length == 0 ? LiteException.INVALID_PASSWORD : LiteException.INVALID_DATABASE);
            failure.Message.Should().Contain("the content of the log stream");
            stream.ToArray().Should().Equal(log);
        }
    }
}
