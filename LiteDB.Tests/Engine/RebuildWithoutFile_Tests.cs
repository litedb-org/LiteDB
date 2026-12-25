using System;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A database in a stream or in memory is never rebuilt. A change that only a rebuild makes must be
    /// refused there: it was ignored, and a caller who set a password took readable data for encrypted.
    /// </summary>
    public class RebuildWithoutFile_Tests
    {
        private const string Marker = "SECRETMARKER";

        public static TheoryData<string, string> Refused()
        {
            var data = new TheoryData<string, string>();
            foreach (var storage in new[] { "stream", "file-stream", ":memory:", ":temp:" })
                foreach (var change in new[] { "password", "empty-password", "other-password", "remove", "collation", "storage", "sql-password", "sql-remove", "sql-collation" })
                    data.Add(storage, change);
            return data;
        }

        [Theory]
        [MemberData(nameof(Refused))]
        public void A_change_that_cannot_be_made_is_refused_and_the_database_goes_on(string storage, string change)
        {
            using var source = new Source(storage, change == "other-password" || change.EndsWith("remove") ? "old" : null);
            source.Insert(1, 3);

            Action rebuild = () => Change(source.Db, change);
            rebuild.Should().Throw<NotSupportedException>().WithMessage("*" + Subject(change) + "*nothing was changed*");

            source.Insert(4, 2);
            source.VerifyRows(5);
            source.Db.Checkpoint();
            source.VerifyRows(5);
            source.VerifyReopened(5);
        }

        [Theory]
        [InlineData("stream", null)]
        [InlineData("stream", "old")]
        [InlineData("file-stream", null)]
        [InlineData("file-stream", "old")]
        [InlineData(":memory:", null)]
        [InlineData(":memory:", "old")]
        [InlineData(":temp:", null)]
        [InlineData(":temp:", "old")]
        public void A_rebuild_that_asks_for_no_change_answers_zero_and_keeps_the_data(string storage, string password)
        {
            using var source = new Source(storage, password);
            source.Insert(1, 3);

            source.Db.Rebuild().Should().Be(0);
            source.Db.Rebuild(new RebuildOptions()).Should().Be(0);
            source.Db.Rebuild(new RebuildOptions { IncludeErrorReport = false }).Should().Be(0);
            source.Db.Rebuild(new RebuildOptions { Password = password, RemovePassword = password == null }).Should().Be(0);
            source.Db.Rebuild(new RebuildOptions { Collation = new Collation(source.Db.Collation.ToString()) }).Should().Be(0);
            using (var reader = source.Db.Execute("REBUILD")) reader.Single().AsInt32.Should().Be(0);
            using (var reader = source.Db.Execute("REBUILD {password: null}")) reader.Single().AsInt32.Should().Be(0);

            source.VerifyRows(3);
            source.VerifyReopened(3);
        }

        // The connection's own mode says nothing about the documents that are stored already.
        [Theory]
        [InlineData(CompactStorageMode.Auto, CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Legacy, CompactStorageMode.Auto)]
        public void The_storage_mode_of_the_connection_is_refused_too(CompactStorageMode written, CompactStorageMode asked)
        {
            using var stream = new MemoryStream();
            using (var engine = new LiteEngine(new EngineSettings { DataStream = stream, CompactStorage = written }))
                engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1, ["name"] = "x" } }, BsonAutoId.ObjectId);
            using (var engine = new LiteEngine(new EngineSettings { DataStream = stream, CompactStorage = asked }))
            {
                Action rebuild = () => engine.Rebuild(new RebuildOptions { CompactStorage = asked });
                rebuild.Should().Throw<NotSupportedException>().WithMessage("*document storage*");
            }
        }

        [Fact]
        public void A_disposed_engine_says_so()
        {
            var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
            engine.Dispose();
            Action rebuild = () => engine.Rebuild(new RebuildOptions { Password = "x" });
            rebuild.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
        }

        [Fact]
        public void Conflicting_options_are_refused_as_for_a_file()
        {
            using var source = new Source("stream", null);
            source.Insert(1, 1);
            Action rebuild = () => source.Db.Rebuild(new RebuildOptions { Password = "x", RemovePassword = true });
            rebuild.Should().Throw<ArgumentException>();
            source.VerifyRows(1);
        }

        [Fact]
        public void An_open_transaction_survives_the_refusal()
        {
            using var source = new Source("stream", null);
            source.Db.BeginTrans().Should().BeTrue();
            source.Insert(1, 2);
            Action rebuild = () => source.Db.Rebuild(new RebuildOptions { Password = "x" });
            rebuild.Should().Throw<NotSupportedException>();
            source.Insert(3, 1);
            source.Db.Commit().Should().BeTrue();
            source.VerifyRows(3);
        }

        [Fact]
        public void A_read_only_stream_refuses_the_change_too()
        {
            var stream = new MemoryStream();
            using (var db = new LiteDatabase(stream)) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            var bytes = stream.ToArray();

            using (var db = new LiteDatabase(new MemoryStream(bytes, writable: false)))
            {
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "x" });
                rebuild.Should().Throw<NotSupportedException>();
                db.Rebuild().Should().Be(0);
                db.GetCollection("rows").Count().Should().Be(1);
            }
        }

        [Fact]
        public void A_filename_next_to_a_data_stream_is_not_touched()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename)) db.GetCollection("other").Insert(new BsonDocument { ["_id"] = 7 });
            var bytes = File.ReadAllBytes(file.Filename);
            var backup = FileHelper.GetSuffixFile(file.Filename, "-backup", false);

            using (var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), Filename = file.Filename }))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                db.Rebuild().Should().Be(0);
                Action rebuild = () => db.Rebuild(new RebuildOptions { Password = "x" });
                rebuild.Should().Throw<NotSupportedException>();
                db.GetCollection("rows").Count().Should().Be(1);
            }

            File.ReadAllBytes(file.Filename).Should().Equal(bytes);
            File.Exists(backup).Should().BeFalse("the file belongs to another database");
        }

        [Theory]
        [InlineData("REBUILD {password: 123}", "password")]
        [InlineData("REBUILD {password: true}", "password")]
        [InlineData("REBUILD {password: {}}", "password")]
        [InlineData("REBUILD {removePassword: 'true'}", "removePassword")]
        [InlineData("REBUILD {removePassword: 1}", "removePassword")]
        [InlineData("REBUILD {collation: 5}", "collation")]
        [InlineData("REBUILD {pasword: 'new'}", "pasword")]
        [InlineData("REBUILD {password: 'new', compactStorage: 'legacy'}", "compactStorage")]
        public void Sql_refuses_an_unknown_option_and_a_wrong_type(string sql, string option)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = "old" }))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                Action rebuild = () => db.Execute(sql).Dispose();
                rebuild.Should().Throw<ArgumentException>().WithMessage("*'" + option + "'*");
                db.GetCollection("rows").Count().Should().Be(1);
            }
            File.Exists(FileHelper.GetSuffixFile(file.Filename, "-backup", false)).Should().BeFalse();
            using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = "old" });
            reopened.GetCollection("rows").Count().Should().Be(1);
        }

        [Theory]
        [InlineData("REBUILD {}, {password: 'new'}")]
        [InlineData("REBUILD {collation: 'en-US/IgnoreCase'} {password: 'new'}")]
        [InlineData("REBUILD {password: 'new'} garbage")]
        public void Sql_refuses_text_after_the_options(string sql)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
            Action rebuild = () => db.Execute(sql).Dispose();
            rebuild.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.UNEXPECTED_TOKEN);
            File.Exists(FileHelper.GetSuffixFile(file.Filename, "-backup", false)).Should().BeFalse();
            db.GetCollection("rows").Count().Should().Be(1);
        }

        [Theory]
        [InlineData("REBUILD {PASSWORD: 'new'}")]
        [InlineData("rebuild {password: 'new', removePassword: false, collation: null};")]
        public void Sql_sets_the_password_of_a_file(string sql)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                db.Execute(sql).Dispose();
            }
            using var reopened = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = "new" });
            reopened.GetCollection("rows").Count().Should().Be(1);
        }

        private static string Subject(string change) =>
            change.EndsWith("collation") ? "collation" : change == "storage" ? "storage" : "password";

        private static void Change(LiteDatabase db, string change)
        {
            switch (change)
            {
                case "password": case "other-password": db.Rebuild(new RebuildOptions { Password = "new" }); break;
                case "empty-password": db.Rebuild(new RebuildOptions { Password = "" }); break;
                case "remove": db.Rebuild(new RebuildOptions { RemovePassword = true }); break;
                case "collation": db.Rebuild(new RebuildOptions { Collation = Collation.Binary }); break;
                case "storage": db.Rebuild(new RebuildOptions { CompactStorage = CompactStorageMode.Legacy }); break;
                case "sql-password": db.Execute("REBUILD {password: 'new'}").Dispose(); break;
                case "sql-remove": db.Execute("REBUILD {removePassword: true}").Dispose(); break;
                case "sql-collation": db.Execute("REBUILD {collation: '" + Collation.Binary + "'}").Dispose(); break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
        }

        private sealed class Source : IDisposable
        {
            private readonly string _password;
            private readonly TempFile _file;
            private readonly Stream _stream;

            internal LiteDatabase Db { get; }

            internal Source(string storage, string password)
            {
                _password = password;
                if (storage == "file-stream") _file = new TempFile();
                _stream = storage == "stream" ? new MemoryStream() : _file == null ? null :
                    new FileStream(_file.Filename, FileMode.Create, FileAccess.ReadWrite);
                this.Db = new LiteDatabase(new LiteEngine(new EngineSettings
                {
                    DataStream = _stream, Filename = _stream == null ? storage : null, Password = password,
                    Collation = new Collation("en-US/IgnoreCase")
                }));
            }

            internal void Insert(int first, int count)
            {
                foreach (var id in Enumerable.Range(first, count))
                    this.Db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id, ["value"] = Marker + id });
            }

            internal void VerifyRows(int count) => Verify(this.Db, count);

            private static void Verify(LiteDatabase db, int count) => db.GetCollection("rows").FindAll().OrderBy(row => row["_id"].AsInt32)
                .Select(row => row["value"].AsString).Should().Equal(Enumerable.Range(1, count).Select(id => Marker + id));

            // The stream still has the password, the collation and the encryption it had before.
            internal void VerifyReopened(int count)
            {
                this.Db.Dispose();
                if (_stream == null) return;
                var bytes = new byte[_stream.Length];
                _stream.Position = 0;
                _stream.ReadFully(bytes, 0, bytes.Length);
                Encoding.UTF8.GetString(bytes).Contains(Marker).Should().Be(_password == null);
                using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(bytes, 0, bytes.Length, true, true), Password = _password });
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                Verify(db, count);
                db.Collation.ToString().Should().Be("en-US/IgnoreCase");
            }

            public void Dispose()
            {
                this.Db.Dispose();
                _stream?.Dispose();
                _file?.Dispose();
            }
        }
    }
}
