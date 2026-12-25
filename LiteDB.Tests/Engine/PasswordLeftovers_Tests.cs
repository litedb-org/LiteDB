using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Safety;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Files that a crash or a refused open left behind must not block a database that has another password now.
    /// </summary>
    public class PasswordLeftovers_Tests : IDisposable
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

        private byte[] SortFileOf(string password)
        {
            var other = Path.Combine(_directory, "other.db");
            using (var db = Open(other, password))
            {
                Fill(db);
                using var rows = db.GetCollection("big").Query().OrderBy("value").ToEnumerable().GetEnumerator();
                rows.MoveNext().Should().BeTrue();
                var bytes = TempFile.ReadAllBytesShared(FileHelper.GetTempFile(other));
                bytes.Length.Should().BeGreaterThan(8192, "the sort must have used its file");
                return bytes;
            }
        }

        [Theory]
        [InlineData("other-password", ConnectionType.Direct)]
        [InlineData("other-password", ConnectionType.Shared)]
        [InlineData("plain", ConnectionType.Direct)]
        [InlineData("plain", ConnectionType.Shared)]
        [InlineData("same-password", ConnectionType.Direct)]
        [InlineData("zeros", ConnectionType.Direct)]
        [InlineData("short", ConnectionType.Direct)]
        [InlineData("empty", ConnectionType.Direct)]
        public void A_leftover_sort_file_does_not_block_a_sort(string leftover, ConnectionType connection)
        {
            var bytes = leftover == "zeros" ? new byte[20000] : leftover == "short" ? new byte[] { 1, 2, 3 } :
                leftover == "empty" ? new byte[0] : SortFileOf(leftover == "plain" ? null : leftover == "same-password" ? "new" : "old");
            using (var db = Open(_live, "new")) Fill(db);
            File.WriteAllBytes(FileHelper.GetTempFile(_live), bytes);

            using (var db = Open(_live, "new", connection))
            {
                // A plain Shared read sorts in a file of its own. Only a transaction that has written uses the sort file.
                // These rows are controls: opening the connection already deletes the leftover.
                if (connection == ConnectionType.Shared)
                {
                    db.BeginTrans().Should().BeTrue();
                    db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 1 });
                }
                VerifySort(db);
                VerifySort(db);
                TempFile.ReadAllBytesShared(FileHelper.GetTempFile(_live)).SequenceEqual(bytes).Should().BeFalse("the sort must have used its file");
                if (connection == ConnectionType.Shared) db.Commit().Should().BeTrue();
            }

            using (var db = Open(_live, "new", connection)) VerifySort(db);
        }

        [Fact]
        public void A_plain_database_sorts_over_an_encrypted_leftover()
        {
            var bytes = SortFileOf("old");
            using (var db = Open(_live, null)) Fill(db);
            File.WriteAllBytes(FileHelper.GetTempFile(_live), bytes);
            using (var db = Open(_live, null)) VerifySort(db);
        }

        [Fact]
        public void A_sort_file_that_somebody_uses_is_not_emptied()
        {
            var bytes = SortFileOf("old");
            var scratch = FileHelper.GetTempFile(_live);
            using (var db = Open(_live, "new")) Fill(db);
            File.WriteAllBytes(scratch, bytes);
            using (var db = Open(_live, "new"))
            {
                using (new FileStream(scratch, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    Action sort = () => VerifySort(db);
                    var failure = sort.Should().Throw<LiteException>().Which;
                    failure.ErrorCode.Should().Be(LiteException.INVALID_PASSWORD);
                    failure.Message.Should().Contain(scratch).And.Contain("open");
                    sort.Should().Throw<LiteException>("a second refusal must not be the last try");
                    TempFile.ReadAllBytesShared(scratch).Should().Equal(bytes);
                }
                db.GetCollection("big").Count().Should().Be(SortedRows);
                VerifySort(db); // the same engine, once the other program is gone
            }
        }

        [Fact]
        public void A_sort_waits_for_a_program_that_looks_at_the_leftover()
        {
            var scratch = FileHelper.GetTempFile(_live);
            using (var db = Open(_live, "new")) Fill(db);
            File.WriteAllBytes(scratch, new byte[20000]);
            using (var db = Open(_live, "new"))
            {
                using var scanner = new FileStream(scratch, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                System.Threading.Timer release = null;
                // Called right before the sort opens its file.
                try
                {
                    using (OracleSelfTestHooks.CountSortSpills(() => release ??= new System.Threading.Timer(
                        _ => scanner.Dispose(), null, 50, System.Threading.Timeout.Infinite))) VerifySort(db);
                    release.Should().NotBeNull("the sort must have used its file");
                }
                finally { release?.Dispose(); }
            }
        }

        [Fact]
        public void A_sort_stream_that_cannot_be_emptied_reports_the_password()
        {
            using var scratch = new FixedStream();
            scratch.Write(new byte[20000], 0, 20000);
            using var engine = new LiteEngine(new EngineSettings { Filename = _live, Password = "new", TempStream = scratch });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Fill(db);
            Action sort = () => VerifySort(db);
            var failure = sort.Should().Throw<LiteException>().Which;
            failure.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
            failure.Message.Should().Contain("sort stream");
        }

        [Fact]
        public void A_sort_interrupted_while_another_opens_the_file_does_not_lose_the_writer()
        {
            using var pool = new StreamPool(new FileStreamFactory(FileHelper.GetTempFile(_live), "new", false, false, scratch: true), false, reopenWriter: true);
            using var opening = new System.Threading.ManualResetEventSlim();
            using var go = new System.Threading.ManualResetEventSlim();
            pool.BeforeOpen = () => { opening.Set(); go.Wait(30_000); };
            Stream first = null;
            Exception interrupted = null;
            var opener = new System.Threading.Thread(() => Record.Exception(() => first = pool.Writer.Value)) { IsBackground = true };
            var waiter = new System.Threading.Thread(() => interrupted = Record.Exception(() => pool.Writer.Value)) { IsBackground = true };
            opener.Start();
            opening.Wait(30_000).Should().BeTrue();
            waiter.Start();
            waiter.Interrupt();
            waiter.Join(20_000).Should().BeTrue();
            go.Set();
            opener.Join(30_000).Should().BeTrue();

            interrupted.Should().BeOfType<System.Threading.ThreadInterruptedException>();
            first.Should().NotBeNull();
            pool.Writer.Value.Should().BeSameAs(first);
            pool.Dispose();
            first.CanWrite.Should().BeFalse("the pool closes the writer it opened");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Only_a_sort_file_is_opened_again_after_a_failure(bool reopen)
        {
            var calls = 0;
            using var pool = new StreamPool(new FileStreamFactory(FileHelper.GetTempFile(_live), null, false, false), false, reopen);
            pool.BeforeOpen = () => { if (++calls <= 2) throw new IOException("open " + calls); };
            for (var i = 0; i < 2; i++) Record.Exception(() => pool.Writer.Value).Should().BeOfType<IOException>();
            var third = Record.Exception(() => pool.Writer.Value);
            if (reopen) third.Should().BeNull();
            else third.Should().BeOfType<IOException>();
            calls.Should().Be(reopen ? 3 : 1);
        }

        [Fact]
        public void A_sort_stream_that_another_engine_uses_is_not_emptied()
        {
            using var scratch = new MemoryStream();
            var other = Path.Combine(_directory, "other.db");
            using var second = new LiteEngine(new EngineSettings { Filename = other, Password = "second", TempStream = scratch });
            using var db2 = new LiteDatabase(second, disposeOnClose: false);
            Fill(db2);
            Action sort = () => VerifySort(db2);
            using (var first = new LiteEngine(new EngineSettings { Filename = _live, Password = "first", TempStream = scratch }))
            using (var db1 = new LiteDatabase(first, disposeOnClose: false))
            {
                Fill(db1);
                using var rows = db1.GetCollection("big").Query().OrderBy("value").ToEnumerable().GetEnumerator();
                rows.MoveNext().Should().BeTrue();
                sort.Should().Throw<LiteException>().WithMessage("*Another open engine*").Which.ErrorCode.Should().Be(LiteException.INVALID_PASSWORD);
                var read = 1;
                while (rows.MoveNext()) read++;
                read.Should().Be(SortedRows);
            }
            VerifySort(db2); // the other engine is closed
        }

        [Theory]
        [InlineData(null, "new")]
        [InlineData("old", "new")]
        [InlineData("old", null)] // a control: a plain log starts over by itself
        public void A_callers_log_stream_works_after_the_password_changed(string before, string after)
        {
            using var log = new MemoryStream();
            using (var engine = new LiteEngine(new EngineSettings { Filename = _live, Password = before, LogStream = log }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                log.Length.Should().BeGreaterThan(0);
                var options = new RebuildOptions { Password = after, RemovePassword = after == null };
                Action rebuild = () => db.Rebuild(options);
                rebuild.Should().Throw<InvalidOperationException>("the stream has the only copy of the commit").WithMessage("*Checkpoint()*");
                db.GetCollection("rows").Count().Should().Be(1);
                db.Checkpoint();
                db.Rebuild(options);
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                db.GetCollection("rows").Count().Should().Be(2);
                db.Checkpoint();
            }
            using (var db = Open(_live, after)) db.GetCollection("rows").Count().Should().Be(2);
        }

        [Fact]
        public void A_sort_stream_of_an_engine_that_was_never_disposed_can_be_used_again()
        {
            using var scratch = new MemoryStream();
            Abandon(scratch);
            for (var i = 0; i < 5; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            using var engine = new LiteEngine(new EngineSettings { Filename = _live, Password = "new", TempStream = scratch });
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            Fill(db);
            VerifySort(db);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void Abandon(Stream scratch)
        {
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), Password = "old", TempStream = scratch });
            var db = new LiteDatabase(engine, disposeOnClose: false);
            Fill(db);
            VerifySort(db);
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

        private sealed class FixedStream : MemoryStream
        {
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        [Theory]
        [InlineData(null, "new")]
        [InlineData("old", "new")]
        [InlineData("old", null)]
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
            failure.Message.Should().Contain(FileHelper.GetLogFile(_live));
            Action wrong = () => Open(_live, "wrong").Dispose();
            wrong.Should().Throw<LiteException>().Which.Message.Should().NotContain("log", "here the data file refuses the password");

            File.ReadAllBytes(_live).Should().Equal(data);
            File.ReadAllBytes(FileHelper.GetLogFile(_live)).Should().Equal(log);
            File.WriteAllBytes(FileHelper.GetLogFile(_live), intact);
            using (var db = Open(_live, "old")) db.GetCollection("rows").Count().Should().Be(2);
        }

        [Fact]
        public void A_foreign_log_shorter_than_a_page_is_named_too()
        {
            using (var db = Open(_live, "old")) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var log = FileHelper.GetLogFile(_live);
            var foreign = Enumerable.Repeat((byte)7, 100).ToArray();
            File.WriteAllBytes(log, foreign);
            Action open = () => Open(_live, "old").Dispose();
            var failure = open.Should().Throw<LiteException>().Which;
            failure.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
            failure.Message.Should().Contain(log);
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
            failure.Message.Should().Contain("log ").And.Contain(":memory:");
            stream.ToArray().Should().Equal(log);
        }
    }
}
