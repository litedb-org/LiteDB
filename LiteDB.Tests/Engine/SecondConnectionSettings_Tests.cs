using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Review of #3132, finding 8: two connections of one process to one file with different options. Options that
    /// only act while a file is opened, created or converted do not refuse the second connection, as with 5.0.21; a
    /// wrong password fails as an open of the file does (217), not as a conflict of settings.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class SecondConnectionSettings_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-second-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SecondConnectionSettings_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
#if NET8_0_OR_GREATER
            LiteDatabase.ReleaseAllIdle();
#endif
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        private LiteDatabase Open(ConnectionType type, string option = null, string password = null)
        {
            return new LiteDatabase(new ConnectionString("filename=" + Filename + ";" + option) { Connection = type, Password = password });
        }

        private static int[] Ids(LiteDatabase db) => db.GetCollection("docs").FindAll().Select(doc => doc["_id"].AsInt32).OrderBy(id => id).ToArray();

        [Theory]
        [InlineData(ConnectionType.Direct, "upgrade=true")]
        [InlineData(ConnectionType.Direct, "initial size=1MB")]
        [InlineData(ConnectionType.Direct, "auto-rebuild=true")]
        [InlineData(ConnectionType.Direct, "index migration limit size=1GB")]
        [InlineData(ConnectionType.Shared, "upgrade=true")]
        [InlineData(ConnectionType.Shared, "initial size=1MB")]
        [InlineData(ConnectionType.Shared, "auto-rebuild=true")]
        [InlineData(ConnectionType.Shared, "index migration limit size=1GB")]
        [InlineData(ConnectionType.Shared, "readonly=true")]
        public void Options_that_act_only_while_opening_do_not_refuse_a_second_connection(ConnectionType type, string option)
        {
            using (var seed = Open(type)) seed.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var expected = 1;
            foreach (var optionFirst in new[] { true, false })
            {
                using var first = Open(type, optionFirst ? option : null);
                Ids(first).Should().HaveCount(expected);
                using var second = Open(type, optionFirst ? null : option);
                var writer = optionFirst ? second : first;
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = ++expected });
                Ids(first).Should().Equal(Enumerable.Range(1, expected));
                Ids(second).Should().Equal(Enumerable.Range(1, expected));
            }
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Another_password_is_refused_as_an_open_of_the_file_refuses_it(ConnectionType type)
        {
            void Refused(string password, int code)
            {
                Action open = () => { using var db = Open(type, password: password); Ids(db); };
                open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(code);
            }

            using (var first = Open(type, password: "right"))
            {
                first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Refused("wrong", LiteException.INVALID_PASSWORD);
                Refused(null, LiteException.INVALID_PASSWORD);
                using var second = Open(type, password: "right");
                Ids(second).Should().Equal(1);
            }
            // The same answers without another connection.
            Refused("wrong", LiteException.INVALID_PASSWORD);
            Refused(null, LiteException.INVALID_PASSWORD);
        }

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void A_password_for_a_plain_file_is_refused_as_an_open_of_the_file_refuses_it(ConnectionType type)
        {
            Action open = () => { using var db = Open(type, password: "any"); Ids(db); };
            using (var first = Open(type))
            {
                first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
            }
            open.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.NOT_ENCRYPTED);
        }

#if NET8_0_OR_GREATER
        // The participant that lingers has the previous password; the file at the path decides.
        [OneFileFact]
        public void A_file_with_another_password_that_replaced_a_lingering_one_opens_with_its_own()
        {
            if (DatabaseFileIdentity.Windows) return;
            var other = Path.Combine(_directory, "other.db");
            using (var db = new LiteDatabase(new ConnectionString { Filename = other, Password = "new" }))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            using (var db = Open(ConnectionType.Shared, "shared linger=60000", "old")) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            File.Copy(other, Filename, overwrite: true);

            using var next = Open(ConnectionType.Shared, "shared linger=60000", "new");
            Ids(next).Should().Equal(2);
        }
#endif
    }
}
