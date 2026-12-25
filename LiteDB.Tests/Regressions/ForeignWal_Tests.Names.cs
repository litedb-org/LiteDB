using System.IO;
using System.Linq;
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
            // "app-log.db" beside "app.db", which 5.0.21 left alone.
            var database = version == "v6" ? Crash(null, 1).Data :
                version == "5.x" ? ConvertedWalFiles.Entry("LegacyWalLarge_5_0_21.zip", "closed-plain.db") :
                version == "encrypted" ? Crash("wal-secret", 1).Data :
                File.ReadAllBytes(TestResource.GetPath(version == "v4" ? "v4.db" : "Issue_2494_EncryptedV4.db"));
            using var files = new Pair(null);
            files.Install(Crash(null, 2).Data, database);
            files.RefusesTwice(connection);
            files.Open(connection).Message.Should().Contain(version == "encrypted" ?
                "or it is encrypted and this data file is not" : "Rename one of the two databases");
            files.Install(null, database);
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
