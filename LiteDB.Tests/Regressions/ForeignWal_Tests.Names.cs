using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    // Another file has, or gets, the name of the log.
    public partial class ForeignWal_Tests
    {
        [Theory]
        [InlineData("v6", "direct")]
        [InlineData("v6", "shared")]
        [InlineData("v6", "shared-one-file")]
        [InlineData("v6", "read-only")]
        [InlineData("5.x", "direct")]
        [InlineData("v4", "direct")]
        [InlineData("encrypted v4", "direct")]
        [InlineData("encrypted", "direct")]
        public void Database_with_the_name_of_the_log_is_kept(string version, string connection)
        {
            // One-file Shared needs .NET 8.
            if (connection == "shared-one-file" && !Connections.Contains(connection)) return;
            // "app-log.db" beside "app.db", which 5.0.21 left alone.
            var database = version == "v6" ? Crash(null, 1).Data :
                version == "5.x" ? ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db") :
                version == "encrypted" ? Crash("wal-secret", 1).Data :
                File.ReadAllBytes(TestResource.GetPath(version == "v4" ? "v4.db" : "Issue_2494_EncryptedV4.db"));
            using var files = new Pair(null);
            files.Install(Crash(null, 2).Data, database);
            files.RefusesTwice(connection);
            files.Open(connection).Message.Should().Contain(version == "encrypted" ?
                "or it is encrypted and this data file is not" : "rename one of the two databases together with its own log file");
            files.Install(null, database);
            files.Open(connection).Message.Should().Match(x => connection == "read-only" || x.Contains(version == "encrypted" ?
                "is encrypted and can hold" : "its log is a database of its own"));
            if (connection != "read-only") files.RefusesTwice(connection);
            File.ReadAllBytes(files.LogName).Should().Equal(database);
        }

        [Fact]
        public void Database_without_its_first_collection_is_kept_beside_v6_and_5x_files()
        {
            byte[] database;
            using (var other = new Pair(null))
            {
                using (var db = other.Database("direct"))
                {
                    db.GetCollection("first").Insert(new BsonDocument());
                    Write(db, 1);
                    db.DropCollection("first");
                }
                database = Pair.Read(other.Filename);
            }
            database[PAGE_SIZE + BasePage.P_PAGE_TYPE].Should().Be((byte)PageType.Empty, "page 1 is free");
            using var files = new Pair(null);
            foreach (var data in new[] { Crash(null, 2).Data, ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db") })
                foreach (var log in new[] { database, ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db") })
                {
                    files.Install(data, log);
                    files.RefusesTwice("direct");
                    files.Open("direct").Message.Should().Contain("its log is a database of its own");
                }
        }

        [Theory]
        [InlineData("commits in its own log")]
        [InlineData("initial size")]
        [InlineData("5.x")]
        public void Database_of_a_single_page_is_kept(string kind)
        {
            // Everything it committed can be in "app-log-log.db".
            byte[] database;
            using (var other = new Pair(null))
            {
                using (var engine = new LiteEngine(new EngineSettings { Filename = other.Filename, InitialSize = kind == "initial size" ? 10 * PAGE_SIZE : 0 }))
                    database = Pair.Read(other.Filename);
            }
            if (kind == "5.x") database = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db").Take(PAGE_SIZE).ToArray();
            // The clock of .NET Framework gives the next database the same creation time for some milliseconds.
            Thread.Sleep(50);
            using var files = new Pair(null);
            foreach (var data in new[] { Crash(null, 2).Data, ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db"), null })
            {
                files.Install(data, database);
                files.RefusesTwice("direct");
                files.Open("direct").Message.Should().Contain("its log is a database of its own");
            }
        }

        [Theory]
        [MemberData(nameof(Passwords))]
        public void Torn_start_of_the_own_conversion_records_is_no_database(string password)
        {
            var original = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db");
            var start = Preamble(password);
            var records = LegacyRecords(original, new byte[0], password, confirmed: true)[0].Wal;
            using var files = new Pair(password);
            // Sectors, and a tear inside the time of the creation, with and without the length of the whole write.
            foreach (var length in new[] { 66, 68, 512, 4096, PAGE_SIZE })
                foreach (var size in new[] { length, PAGE_SIZE, PAGE_SIZE + 100, 2 * PAGE_SIZE })
                {
                    if (size < length) continue;
                    var log = records.Take(start + length).Concat(new byte[size - length]).ToArray();
                    files.Install(original, log);
                    files.Open("direct").Should().BeNull("{0} of {1} bytes are written", length, size);
                }
        }

        [Fact]
        public void First_conversion_record_of_another_file_is_no_database()
        {
            var original = ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", "plain.db");
            var record = LegacyRecords(original, new byte[0], null, confirmed: true)[0].Wal.Take(PAGE_SIZE).ToArray();
            using var files = new Pair(null);
            files.Install(Crash(null, 2).Data, record);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("records of its conversion").And.NotContain("a database of its own");
            files.Install(null, record);
            files.Open("direct").Should().BeNull("it commits nothing");
        }

        [Fact]
        public void Database_with_a_damaged_header_and_the_name_of_the_log_is_kept()
        {
            var database = Crash(null, 1, checkpoint: true).Data;
            database[PAGE_SIZE - 1] ^= 1;
            using var files = new Pair(null);
            files.Install(Crash(null, 2).Data, database);
            files.RefusesTwice("direct");
            files.Open("direct").Message.Should().Contain("a database of its own");
        }

        [Theory]
        [InlineData(null, "direct")]
        [InlineData("wal-secret", "direct")]
        [InlineData(null, "shared")]
        public void Document_with_the_bytes_of_a_footer_does_not_hide_a_database_with_the_name_of_the_log(string password, string connection)
        {
            byte[] database;
            using (var other = new Pair(password))
            {
                using (var db = other.Database("direct"))
                {
                    db.GetCollection("dropped").Insert(new BsonDocument { ["_id"] = 1 });
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 0 });
                    db.DropCollection("dropped");
                    db.Checkpoint();
                    // The magic of a descriptor, and position 0. The page that becomes free is page 1.
                    var content = new byte[7000];
                    BitConverter.GetBytes(0x314C4E524A42444CL).CopyTo(content, 73);
                    for (var i = 1; i < 10; i++) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = i, ["b"] = content });
                }
                database = Pair.Read(other.Filename);
            }
            var plain = ConvertedWalFiles.Plaintext(database, password);
            HeaderJournal.StartsWithFooter(new MemoryStream(plain)).Should().BeFalse();
            BitConverter.ToInt64(plain, PAGE_SIZE + 132).Should().Be(0x314C4E524A42444CL, "the test must place the bytes there");
            using var files = new Pair(password);
            foreach (var data in new[] { null, Crash(password, 1, checkpoint: true).Data })
            {
                files.Install(data, database);
                files.RefusesTwice(connection);
                files.Open(connection).Message.Should().Contain("a database of its own");
            }
        }

        [Fact]
        public void Database_in_the_log_stream_is_named()
        {
            using var data = new MemoryStream();
            using var log = new MemoryStream(Crash(null, 1, checkpoint: true).Data);
            var before = log.ToArray();
            FluentActions.Invoking(() => new LiteEngine(Settings(data, log, null, 4)).Dispose()).Should().Throw<LiteException>()
                .Which.Message.Should().Contain("a database of its own").And.Contain("a log stream of its own");
            log.ToArray().Should().Equal(before);
        }

        [Fact]
        public void Database_that_lost_page_1_in_its_first_checkpoint_is_kept()
        {
            // Encrypted, a page that was not written yet is no blank page.
            var database = ConvertedWalFiles.Rewrite(Crash("wal-secret", 1).Data, "wal-secret", x =>
            {
                for (var i = PAGE_SIZE; i < 2 * PAGE_SIZE; i++) x[i] = (byte)(i * 7);
            });
            using var files = new Pair("wal-secret");
            foreach (var data in new[] { Crash("wal-secret", 2).Data, null })
            {
                files.Install(data, database);
                files.RefusesTwice("direct");
                files.Open("direct").Message.Should().Contain("its log is a database of its own");
            }
        }

        [Fact]
        public void Log_of_5x_that_starts_with_a_commit_of_the_header_is_no_database()
        {
            var data = ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db");
            byte[] Commit(int page, uint transaction)
            {
                var bytes = data.Skip(page * PAGE_SIZE).Take(PAGE_SIZE).ToArray();
                var slice = new BufferSlice(bytes, 0, PAGE_SIZE);
                slice.Write(transaction, BasePage.P_TRANSACTION_ID);
                slice.Write(true, BasePage.P_IS_CONFIRMED);
                return bytes;
            }
            using var files = new Pair(null);
            files.Install(data, Commit(0, 2).Concat(Commit(1, 3)).ToArray());
            files.Open("direct").Should().BeNull();
        }

        [Theory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Checkpoint_after_a_first_frame_was_cut_off_reads_the_new_one(string password)
        {
            var (data, wal) = Crash(password, 7);
            using var files = new Pair(password);
            // The check of the log read the page of this frame, and the open cut the log.
            foreach (var length in new[] { PAGE_SIZE, PAGE_SIZE + 16 })
            {
                files.Install(data, wal.Take(Preamble(password) + length).ToArray());
                using var db = files.Database("direct");
                db.UserVersion = 3;
                db.Checkpoint();
                db.UserVersion.Should().Be(3);
            }
        }

        [Theory]
        [InlineData("direct", false)]
        [InlineData("direct", true)]
        [InlineData("shared", true)]
        [InlineData("shared-one-file", true)]
        public void Close_keeps_a_log_that_was_put_in_the_place_of_its_own(string connection, bool write)
        {
            // Windows does not let the names of open files change.
            if (Path.DirectorySeparatorChar == '\\') return;
            var (data, wal) = Crash(null, 7);
            using var files = new Pair(null);
            using (var db = files.Database("direct")) Write(db, 1);
            var database = files.Database(connection);
            if (write) Write(database, 2);
            database.Checkpoint();
            foreach (var (name, content) in new[] { (files.Filename, data), (files.LogName, wal) })
            {
                File.WriteAllBytes(name + ".new", content);
                File.Delete(name);
                File.Move(name + ".new", name);
            }
            // One-file Shared reports that its files were replaced.
            Xunit.Record.Exception(database.Dispose);
            File.ReadAllBytes(files.LogName).Should().Equal(wal);
            files.Values("direct").Should().Equal(Enumerable.Repeat(7, Documents));
        }
    }
}
