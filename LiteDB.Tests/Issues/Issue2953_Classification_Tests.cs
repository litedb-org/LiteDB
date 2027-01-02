using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>What must not be called damage: healthy files, failing storage and wrong arguments.</summary>
    public class Issue2953_Classification_Tests
    {
        [Theory]
        [InlineData("stale", null)]
        [InlineData("stale", LegacyIndexFixtures.Password)]
        [InlineData("indexes", null)]
        [InlineData("indexes", LegacyIndexFixtures.Password)]
        public void A_file_of_the_released_package_is_not_rebuilt(string name, string password)
        {
            using var file = LegacyIndexFixtures.Extract(name, password);

            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, Password = password, AutoRebuild = true }))
            {
                foreach (var collectionName in db.GetCollectionNames().ToArray())
                {
                    var collection = db.GetCollection(collectionName);
                    collection.FindAll().Count().Should().Be(collection.Count());
                    collection.DeleteAll();
                    db.DropCollection(collectionName).Should().BeTrue();
                }
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }

            File.Exists(Issue2953_Tests.BackupName(file.Filename)).Should().BeFalse();
        }

        [Theory]
        [InlineData(typeof(IOException))]
        [InlineData(typeof(NotSupportedException))]
        [InlineData(typeof(ArgumentException))]
        [InlineData(typeof(InvalidDataException))]
        public void A_failing_read_keeps_its_error_and_does_not_mark_the_file(Type type)
        {
            var source = new DamagedLegacyFile();
            var reported = 0;
            // Every read of the file fails once, one per open
            for (var failure = 1; ; failure++)
            {
                var stream = new FailingStream(source.Bytes, failure, type);
                var error = Record.Exception(() =>
                {
                    using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), AutoRebuild = true }));
                    db.GetCollection(DamagedLegacyFile.Rows).FindAll().Count().Should().Be(DamagedLegacyFile.RowCount);
                });

                if (!stream.Failed)
                {
                    error.Should().BeNull();
                    reported.Should().BeGreaterThan(20, "the test must reach the reads of the documents and indexes");
                    return;
                }

                if (error != null) // the engine can repeat a read
                {
                    (error is LiteException lite && lite.ErrorCode == LiteException.INVALID_DATAFILE_STATE).Should().BeFalse(error.ToString());
                    error.ToString().Should().Contain(FailingStream.Message);
                    reported++;
                }
                stream.ToArray()[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
            }
        }

        [Fact]
        public void Too_little_stack_for_a_deep_document_is_not_damage()
        {
            StorageDamage.IsDamage(LiteException.DocumentNestingStack()).Should().BeFalse();
            StorageDamage.IsDamage(LiteException.InvalidDatafileState("damaged")).Should().BeTrue();
        }

        [Fact]
        public void Bytes_of_a_caller_are_not_called_a_damaged_data_file()
        {
            var bytes = BsonSerializer.Serialize(DamagedLegacyFile.Row(1));

            for (var i = 0; i < bytes.Length - 1; i++)
            {
                var damaged = (byte[])bytes.Clone();
                damaged[i] ^= 0x80;
                var error = Record.Exception(() => BsonSerializer.Deserialize(damaged));
                if (error == null) continue;

                error.Message.Should().NotContain("data block", "no data file is involved");
                error.Data.Contains(HeaderPage.CollationDataKey).Should().BeFalse();
            }
        }

        [Fact]
        public void A_wrong_argument_neither_stops_the_engine_nor_marks_the_file()
        {
            var source = new DamagedLegacyFile();
            using var file = new TempFile();
            source.Save(file.Filename, null);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true))
            {
                var rows = db.GetCollection(DamagedLegacyFile.Rows);
                foreach (var mistake in new Action[]
                {
                    () => rows.EnsureIndex("broken", "$.name +"),
                    () => rows.EnsureIndex("unique", "$.group", true),
                    () => rows.Insert(DamagedLegacyFile.Row(1)),
                    () => rows.Insert(DamagedLegacyFile.Row(500).With("_id", BsonValue.MaxValue)),
                    () => rows.Insert(DamagedLegacyFile.Row(500).With("name", new string('k', 2000))),
                    () => rows.Find("$.name = ").Count()
                })
                {
                    var error = Record.Exception(mistake);
                    error.Should().NotBeNull();
                    (error is LiteException lite && lite.ErrorCode == LiteException.INVALID_DATAFILE_STATE).Should().BeFalse(error.ToString());
                    rows.Count().Should().Be(DamagedLegacyFile.RowCount);
                }
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
            File.Exists(Issue2953_Tests.BackupName(file.Filename)).Should().BeFalse();
        }

        [Theory]
        [InlineData("insert")]
        [InlineData("update")]
        [InlineData("upsert")]
        public void Damage_in_the_documents_of_the_caller_only_rolls_back(string operation)
        {
            var damaged = new DamagedLegacyFile();
            damaged.RowBytes(23).Write(-1, DataBlock.P_BUFFER);
            using var sourceFile = new TempFile();
            using var file = new TempFile();
            damaged.Save(sourceFile.Filename, null);
            new DamagedLegacyFile().Save(file.Filename, null);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct))
            {
                var rows = db.GetCollection(DamagedLegacyFile.Rows);

                using (var sourceDb = Issue2953_Tests.Open(sourceFile.Filename, null, ConnectionType.Direct, readOnly: true))
                {
                    var documents = sourceDb.GetCollection(DamagedLegacyFile.Rows).FindAll().Select(x => x.With("name", x["name"].AsString + "x"));
                    if (operation == "insert") documents = documents.Select(x => x.With("_id", x["_id"].AsInt32 + 1000));
                    Issue2953_Tests.AssertDamage(Record.Exception(() => Write(rows, documents)));
                }

                rows.FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x.ToString())
                    .Should().Equal(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(x => DamagedLegacyFile.Row(x).ToString()));
                rows.Insert(DamagedLegacyFile.Row(500));

                // An I/O error of the caller is not one of this database either
                Record.Exception(() => Write(rows, Failing())).Should().BeOfType<IOException>().Which.Message.Should().Be(FailingStream.Message);
                rows.Count().Should().Be(DamagedLegacyFile.RowCount + 1);
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);

            void Write(ILiteCollection<BsonDocument> rows, IEnumerable<BsonDocument> documents)
            {
                if (operation == "insert") rows.Insert(documents);
                else if (operation == "update") rows.Update(documents);
                else rows.Upsert(documents);
            }

            IEnumerable<BsonDocument> Failing()
            {
                yield return DamagedLegacyFile.Row(operation == "insert" ? 2000 : 1).With("name", "changed");
                throw new IOException(FailingStream.Message);
            }
        }

        [Fact]
        public void Damage_that_an_operation_reads_from_its_own_database_still_marks_the_file()
        {
            var source = new DamagedLegacyFile();
            source.RowBytes(23).Write(-1, DataBlock.P_BUFFER);
            using var file = new TempFile();
            source.Save(file.Filename, null);

            // The indexes are up to date, so the open reads no document
            Issue2953_Tests.AssertDamage(Record.Exception(() =>
            {
                using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
                db.GetCollection("copy").Insert(db.GetCollection(DamagedLegacyFile.Rows).FindAll());
            }));

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().NotBe(0);
        }

        [Theory]
        [InlineData("delete")]
        [InlineData("dispose")]
        public void Damage_in_another_database_of_the_caller_never_stops_the_engine(string place)
        {
            var error = LiteException.InvalidDatafileState("another database");
            using var file = new TempFile();
            new DamagedLegacyFile().Save(file.Filename, null);

            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename }))
            {
                Record.Exception(() =>
                {
                    if (place == "delete") engine.Delete(DamagedLegacyFile.Rows, Ids());
                    else engine.Insert("new", new FailingDispose(error), BsonAutoId.Int32);
                }).Should().BeSameAs(error);

                engine.Insert(DamagedLegacyFile.Rows, new[] { DamagedLegacyFile.Row(500) }, BsonAutoId.Int32).Should().Be(1);
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection(DamagedLegacyFile.Rows).Count().Should().Be(DamagedLegacyFile.RowCount + 1);
                db.CollectionExists("new").Should().BeFalse();
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);

            IEnumerable<BsonValue> Ids()
            {
                yield return 1;
                throw error;
            }
        }

        private sealed class FailingDispose : IEnumerable<BsonDocument>, IEnumerator<BsonDocument>
        {
            private readonly Exception _error;
            private int _count;

            public FailingDispose(Exception error) => _error = error;

            public BsonDocument Current { get; } = new BsonDocument();

            object System.Collections.IEnumerator.Current => this.Current;

            public bool MoveNext() => _count++ == 0;

            public void Reset() => _count = 0;

            public void Dispose() => throw _error;

            public IEnumerator<BsonDocument> GetEnumerator() => this;

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Listing_the_pages_in_a_transaction_does_not_disturb_later_operations(ConnectionType connection)
        {
            using var file = new TempFile();
            new DamagedLegacyFile().Save(file.Filename, null);

            using (var db = Issue2953_Tests.Open(file.Filename, null, connection, autoRebuild: true))
            {
                var rows = db.GetCollection(DamagedLegacyFile.Rows);
                rows.Insert(DamagedLegacyFile.Row(500));
                db.BeginTrans().Should().BeTrue();
                db.Execute("SELECT $ FROM $page_list").ToArray().Should().NotBeEmpty();
                rows.FindAll().Count().Should().Be(DamagedLegacyFile.RowCount + 1);
                rows.Insert(DamagedLegacyFile.Row(501));
                db.Execute("SELECT $ FROM $page_list").ToArray().Should().NotBeEmpty();
                rows.Delete(1).Should().BeTrue();
                rows.FindById(501)["_id"].AsInt32.Should().Be(501);
                db.Commit().Should().BeTrue();
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
            File.Exists(Issue2953_Tests.BackupName(file.Filename)).Should().BeFalse();
        }

        [Fact]
        public void Dumping_the_pages_ends_although_the_header_counts_billions()
        {
            var source = new DamagedLegacyFile();
            source.Header.Write(uint.MaxValue - 5, HeaderPage.P_LAST_PAGE_ID);
            using var stream = new MemoryStream(source.Bytes);
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), ReadOnly = true, LegacyIndexScan = true }));

            db.Execute("SELECT $ FROM $dump").ToArray().Length.Should().Be((int)source.PageCount);
        }

        [Fact]
        public void A_link_past_the_longest_possible_stream_is_damage()
        {
            var source = new DamagedLegacyFile();
            source.Header.Write(uint.MaxValue - 5, HeaderPage.P_LAST_PAGE_ID);
            source.NodeBytes("_id", 23).Write(new PageAddress(0x10000000, 0), 17);
            using var stream = new MemoryStream(source.Bytes);
            using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, LogStream = new MemoryStream(), ReadOnly = true, LegacyIndexScan = true }));

            Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection(DamagedLegacyFile.Rows).FindAll().Count()));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Pages_that_no_transaction_wrote_are_not_damage(bool blank)
        {
            var source = new DamagedLegacyFile();
            var last = source.PageCount - 1;
            // The process ended after the header counted them
            source.Header.Write(last + 3, HeaderPage.P_LAST_PAGE_ID);
            using var file = new TempFile();
            source.Save(file.Filename, null);
            if (blank)
            {
                using var stream = new FileStream(file.Filename, FileMode.Open);
                stream.SetLength(stream.Length + 2 * PAGE_SIZE);
            }

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true))
            {
                db.Execute("SELECT $ FROM $dump").ToArray().Count(x => x["pageID"].AsInt32 > 0).Should().BeGreaterOrEqualTo((int)last);
                db.Execute($"SELECT $ FROM $dump({last + 3})").ToArray().Should().BeEmpty();
                db.Execute("SELECT $ FROM $page_list").ToArray().Should().NotBeEmpty();
                db.Execute($"SELECT $ FROM $page_list({last + 2})").ToArray().Should().BeEmpty();
                db.BeginTrans().Should().BeTrue();
                db.Execute($"SELECT $ FROM $page_list({last + 2})").ToArray().Should().BeEmpty();
                db.Rollback().Should().BeTrue();
                db.Execute("SELECT $ FROM $page_list(100000)").ToArray().Should().BeEmpty();
                db.Execute("SELECT $ FROM $page_list(-5)").ToArray().Should().BeEmpty();
                db.GetCollection(DamagedLegacyFile.Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
            }

            File.ReadAllBytes(file.Filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(0);
            File.Exists(Issue2953_Tests.BackupName(file.Filename)).Should().BeFalse();
        }

        [Fact]
        public void A_timeout_that_no_lock_accepts_is_refused_before_it_is_stored()
        {
            using var db = new LiteDatabase(new MemoryStream());

            Record.Exception(() => db.Timeout = TimeSpan.FromDays(100)).Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(0);
            db.Timeout = TimeSpan.FromDays(20);
            db.GetCollection("a").Insert(new BsonDocument());
        }

        [Fact]
        public void A_damaged_confirmation_flag_does_not_commit_half_a_transaction()
        {
            var source = new DamagedLegacyFile();
            foreach (var pageID in source.Pages(DamagedLegacyFile.Rows, PageType.Data)) source.Page(pageID)[BasePage.P_IS_CONFIRMED] = 1;
            using var file = new TempFile();
            using var crashed = new TempFile();
            var crashedLog = FileHelper.GetLogFile(crashed.Filename);
            source.Save(file.Filename, null);

            using (var engine = new LiteEngine(new EngineSettings { Filename = file.Filename, TransactionPageLimit = 4 }))
            using (var db = new LiteDatabase(engine))
            {
                db.CheckpointSize = 0;
                db.BeginTrans().Should().BeTrue();
                db.GetCollection(DamagedLegacyFile.Rows).DeleteMany("_id > 0").Should().Be(DamagedLegacyFile.RowCount);
                // The process ends here
                File.WriteAllBytes(crashed.Filename, TempFile.ReadAllBytesShared(file.Filename));
                var log = TempFile.ReadAllBytesShared(FileHelper.GetLogFile(file.Filename));
                log.Length.Should().BeGreaterThan(0, "the transaction must have written pages");
                File.WriteAllBytes(crashedLog, log);
                db.Rollback();
            }

            using (var db = Issue2953_Tests.Open(crashed.Filename, null, ConnectionType.Direct))
            {
                db.GetCollection(DamagedLegacyFile.Rows).FindAll().Select(x => x.ToString())
                    .Should().BeEquivalentTo(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(x => DamagedLegacyFile.Row(x).ToString()));
            }
        }

        internal sealed class FailingStream : MemoryStream
        {
            internal const string Message = "the disk does not answer";
            private readonly int _failure;
            private readonly Type _type;
            private int _reads;

            internal bool Failed { get; private set; }

            internal FailingStream(byte[] bytes, int failure, Type type)
            {
                this.Write(bytes, 0, bytes.Length);
                this.Position = 0;
                _failure = failure;
                _type = type;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (++_reads == _failure)
                {
                    this.Failed = true;
                    // no Activator: trimming removes the constructors
                    throw _type == typeof(IOException) ? new IOException(Message)
                        : _type == typeof(NotSupportedException) ? new NotSupportedException(Message)
                        : _type == typeof(ArgumentException) ? new ArgumentException(Message)
                        : _type == typeof(InvalidDataException) ? new InvalidDataException(Message)
                        : (Exception)new InvalidOperationException("No such error: " + _type);
                }

                return base.Read(buffer, offset, count);
            }
        }
    }
}
