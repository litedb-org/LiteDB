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
    /// <summary>The rebuild finds the same commits in a 5.x log as a normal open.</summary>
    public class Issue2953_Logs_Tests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_page_after_a_blank_one_counts(bool rebuild)
        {
            var source = new DamagedLegacyFile();

            Value(source, rebuild, new byte[PAGE_SIZE], Commit(source, 'x', 7)).Should().Be('x');
        }

        [Fact]
        public void A_log_that_ends_within_a_page_is_reported()
        {
            var source = new DamagedLegacyFile();
            source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, source.Bytes);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), Commit(source, 'x', 7).Concat(new byte[] { 1, 2, 3 }).ToArray());

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);

            db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString)
                .Should().Contain("The log ends within a page: its last 3 bytes are not used");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_transaction_ID_that_is_used_again_does_not_bring_old_pages_back(bool rebuild)
        {
            var source = new DamagedLegacyFile();
            // The last commit changes another page
            var other = source.Buffer(source.CollectionPageID(DamagedLegacyFile.Rows)).ToArray();
            Confirm(other, 2);

            Value(source, rebuild, Commit(source, 'x', 2), Commit(source, 'y', 1), other).Should().Be('y');
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_old_page_with_the_transaction_ID_of_a_later_commit_does_not_replace_the_new_one(bool rebuild)
        {
            var source = new DamagedLegacyFile();
            // Page of commit 1 that names transaction 3
            var old = Commit(source, 'x', 3);
            old[BasePage.P_IS_CONFIRMED] = 0;
            var other = source.Buffer(source.CollectionPageID(DamagedLegacyFile.Rows)).ToArray();
            Confirm(other, 1);
            var last = (byte[])other.Clone();
            Confirm(last, 3);

            Value(source, rebuild, old, other, Commit(source, 'y', 2), last).Should().Be('y');
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void A_damaged_header_byte_without_a_meaning_in_5x_stays_without_one(ConnectionType connection)
        {
            var source = new DamagedLegacyFile();
            source.Header[EnginePragmas.P_INDEX_ORDER_VERSION] = 64;
            using var file = new TempFile();
            File.WriteAllBytes(file.Filename, source.Bytes);
            var log = FileHelper.GetLogFile(file.Filename);
            byte[] data, commits;

            using (var db = Issue2953_Tests.Open(file.Filename, null, connection))
            {
                for (var i = 0; i < 3; i++) db.GetCollection("rows").FindById(1)["_id"].AsInt32.Should().Be(1);
                // A process that ends now leaves the new version in the log
                data = Read(file.Filename);
                commits = File.Exists(log) ? Read(log) : new byte[0];
            }

            File.WriteAllBytes(file.Filename, data);
            File.WriteAllBytes(log, commits);
            using var reopened = Issue2953_Tests.Open(file.Filename, null, connection);
            reopened.GetCollection("rows").FindById(1)["_id"].AsInt32.Should().Be(1);
        }

        [Theory]
        [InlineData(BasePage.P_IS_CONFIRMED, null)]
        [InlineData(BasePage.P_PAGE_FORMAT, null)]
        [InlineData(EnginePragmas.P_INDEX_ORDER_VERSION, null)]
        [InlineData(BasePage.P_PAGE_FORMAT, "secret")]
        public void A_process_that_ends_at_any_write_of_the_first_open_leaves_a_file_that_opens(int position, string password)
        {
            var source = new DamagedLegacyFile();
            source.Header[position] = 1;
            using var file = new TempFile();
            source.Save(file.Filename, password);
            var before = File.ReadAllBytes(file.Filename);
            var writes = new List<Action<Stream, Stream>>();
            using (var data = new RecordingStream(before, change => writes.Add((d, l) => change(d))))
            using (var log = new RecordingStream(new byte[0], change => writes.Add((d, l) => change(l))))
            using (new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log, Password = password })))
            {
                writes.Should().HaveCountGreaterThan(5);
            }

            for (var count = 1; count <= writes.Count; count++)
            {
                using var data = new MemoryStream();
                using var log = new MemoryStream();
                data.Write(before, 0, before.Length);
                foreach (var write in writes.Take(count)) write(data, log);

                using var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log, Password = password }));
                db.GetCollection("rows").Count().Should().Be(DamagedLegacyFile.RowCount, "write {0} of {1} was the last", count, writes.Count);
            }
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("secret", true)]
        [InlineData(null, false)]
        public void The_log_of_another_database_never_replaces_the_documents(string password, bool automatic)
        {
            var source = new DamagedLegacyFile();
            var other = source.Header.ToArray();
            new BufferSlice(other, 0, PAGE_SIZE).Write(DateTime.UtcNow.AddDays(-1).Ticks, HeaderPage.P_CREATION_TIME);
            Confirm(other, 1);
            if (automatic) source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            source.Save(file.Filename, password);
            var log = FileHelper.GetLogFile(file.Filename);
            Issue2953_Values_Tests.Save(log, password, other);
            var before = File.ReadAllBytes(file.Filename);
            var commits = File.ReadAllBytes(log);

            for (var open = 0; open < 2; open++)
            {
                Action rebuild = () =>
                {
                    if (automatic) Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct, autoRebuild: true).Dispose();
                    else new RebuildService(new EngineSettings { Filename = file.Filename }).Rebuild(new RebuildOptions(), Collation.Default);
                };
                rebuild.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
                File.ReadAllBytes(file.Filename).Should().Equal(before);
                File.ReadAllBytes(log).Should().Equal(commits);
                File.Exists(backup.Name).Should().BeFalse();
            }

            // As the message says
            File.Delete(log);
            using var db = Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct, autoRebuild: true);
            db.GetCollection("rows").Count().Should().Be(DamagedLegacyFile.RowCount);
        }

        private static byte[] Read(string filename)
        {
            using var stream = new FileStream(filename, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }

        /// <summary>The first letter of the payload of row 1, with these pages in the log.</summary>
        private static char Value(DamagedLegacyFile source, bool rebuild, params byte[][] log)
        {
            if (rebuild) source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, source.Bytes);
            File.WriteAllBytes(FileHelper.GetLogFile(file.Filename), log.SelectMany(x => x).ToArray());

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            File.Exists(backup.Name).Should().Be(rebuild);
            return db.GetCollection("rows").FindById(1)["payload"].AsString[0];
        }

        private static byte[] Commit(DamagedLegacyFile source, char value, uint transactionID)
        {
            var bytes = source.Buffer(source.RowAddress(1).PageID).ToArray();
            var page = new BufferSlice(bytes, 0, PAGE_SIZE);
            var row = DamagedLegacyFile.Find(page, "name-001");
            bytes[row + DamagedLegacyFile.Find(page.Slice(row, PAGE_SIZE - row), "pppppppppp")] = (byte)value;
            Confirm(bytes, transactionID);
            return bytes;
        }

        private static void Confirm(byte[] page, uint transactionID)
        {
            new BufferSlice(page, 0, PAGE_SIZE).Write(transactionID, BasePage.P_TRANSACTION_ID);
            page[BasePage.P_IS_CONFIRMED] = 1;
        }

        private class RecordingStream : MemoryStream
        {
            private readonly Action<Action<Stream>> _record;

            public RecordingStream(byte[] content, Action<Action<Stream>> record)
            {
                base.Write(content, 0, content.Length);
                this.Position = 0;
                _record = record;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                var position = this.Position;
                var bytes = buffer.Skip(offset).Take(count).ToArray();
                _record(stream =>
                {
                    stream.Position = position;
                    stream.Write(bytes, 0, bytes.Length);
                });
                base.Write(buffer, offset, count);
            }

            public override void SetLength(long value)
            {
                _record(stream => stream.SetLength(value));
                base.SetLength(value);
            }
        }
    }
}
