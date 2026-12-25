using System;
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

        [Fact]
        public void A_failing_read_is_an_IO_error_and_does_not_mark_the_file()
        {
            var source = new DamagedLegacyFile();
            var reported = 0;
            // Every read of the file fails once, one per open
            for (var failure = 1; ; failure++)
            {
                var stream = new FailingStream(source.Bytes, failure);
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
        public void Bytes_of_a_caller_are_not_called_a_damaged_data_file()
        {
            var bytes = BsonSerializer.Serialize(DamagedLegacyFile.Row(1));

            for (var i = 0; i < bytes.Length - 1; i++)
            {
                var damaged = (byte[])bytes.Clone();
                damaged[i] ^= 0x80;
                var error = Record.Exception(() => BsonSerializer.Deserialize(damaged));
                (error?.Message ?? "").Should().NotContain("data block", "no data file is involved");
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

        private sealed class FailingStream : MemoryStream
        {
            internal const string Message = "the disk does not answer";
            private readonly int _failure;
            private int _reads;

            internal bool Failed { get; private set; }

            internal FailingStream(byte[] bytes, int failure)
            {
                this.Write(bytes, 0, bytes.Length);
                this.Position = 0;
                _failure = failure;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (++_reads == _failure)
                {
                    this.Failed = true;
                    throw new IOException(Message);
                }

                return base.Read(buffer, offset, count);
            }
        }
    }
}
