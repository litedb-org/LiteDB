using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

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
            files.Open(connection).Message.Should().Contain("it is a database of its own");
            files.Install(null, database);
            if (connection != "read-only") files.RefusesTwice(connection);
            File.ReadAllBytes(files.LogName).Should().Equal(database);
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
