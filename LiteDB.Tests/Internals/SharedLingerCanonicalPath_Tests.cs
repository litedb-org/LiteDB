#if NET8_0_OR_GREATER
using System;
using System.IO;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger S8: connection reuse finds the parked connection by the canonical path, so every
    /// spelling of one file (a linked directory, a linked file, another case on a case-insensitive volume)
    /// adopts it, and a link that now names another file never does. Before S8 the lookup compared the
    /// opener's full path with the canonical key, and a path through a symlink (the macOS temp directory
    /// /var -> /private/var) re-attached and evicted the parked connection on every open.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerCanonicalPath_Tests : IDisposable
    {
        private readonly string _root = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-canonical-" + Guid.NewGuid().ToString("N"));

        public SharedLingerCanonicalPath_Tests() => Directory.CreateDirectory(_root);

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle();
            WindowsFileRelease.DeleteDirectory(_root);
        }

        private static ConnectionString Connection(string filename) =>
            new ConnectionString { Filename = filename, Connection = ConnectionType.Shared, SharedOneFile = true, SharedLinger = 1000 };

        // Opens, reads (or seeds), disposes; returns the connection the database used.
        private static SharedEngine Use(string filename, int? seed = null, int read = 1)
        {
            using var db = new LiteDatabase(Connection(filename));
            var docs = db.GetCollection("docs");
            if (seed.HasValue) docs.Insert(new BsonDocument { ["_id"] = seed.Value });
            (docs.FindById(seed ?? read) != null).Should().BeTrue("the row is there");
            return DatabaseEngine.Shared(db);
        }

        private static int Count(string filename)
        {
            using var db = new LiteDatabase(Connection(filename));
            return db.GetCollection("docs").Count();
        }

        private string Real(string name)
        {
            var directory = Path.Combine(_root, name);
            Directory.CreateDirectory(directory);
            return directory;
        }

        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Linked_directory_reuses_the_parked_connection_in_either_order(bool linkFirst)
        {
            var real = Real("real");
            var link = Path.Combine(_root, "link");
            Directory.CreateSymbolicLink(link, real);
            var viaReal = Path.Combine(real, "test.db");
            var viaLink = Path.Combine(link, "test.db");
            var first = Use(linkFirst ? viaLink : viaReal, seed: 1);
            first.Parked.Should().BeTrue("the last Dispose parked the connection");

            var second = Use(linkFirst ? viaReal : viaLink);
            second.Should().BeSameAs(first, "both spellings name one file: the opener adopts the parked connection");
            Use(linkFirst ? viaLink : viaReal).Should().BeSameAs(first, "and back again");
            first.Disposed.Should().BeFalse();
        }

        [OneFileFact]
        public void Linked_file_reuses_the_parked_connection()
        {
            var real = Real("real");
            var other = Real("other");
            var viaReal = Path.Combine(real, "test.db");
            var viaLink = Path.Combine(other, "alias.db");
            var first = Use(viaReal, seed: 1);
            File.CreateSymbolicLink(viaLink, viaReal);

            Use(viaLink).Should().BeSameAs(first, "a file link to the database adopts its parked connection");
            Use(viaReal).Should().BeSameAs(first);
        }

        [OneFileFact]
        public void Linked_file_with_its_own_wal_is_left_to_the_cold_open_which_refuses_it()
        {
            var real = Real("real");
            var other = Real("other");
            var viaReal = Path.Combine(real, "test.db");
            var viaLink = Path.Combine(other, "alias.db");
            var first = Use(viaReal, seed: 1);
            File.CreateSymbolicLink(viaLink, viaReal);
            File.WriteAllBytes(FileHelper.GetLogFile(viaLink), new byte[] { 1 });

            Action open = () => Use(viaLink);
            open.Should().Throw<IOException>().WithMessage("*alias has a separate WAL*",
                "adoption must not bypass the cold open's refusal of an alias with a WAL of its own");
            first.Disposed.Should().BeFalse("the refused opener does not touch the parked connection");
            Use(viaReal).Should().BeSameAs(first);
        }

        [OneFileFact]
        public void Link_that_now_names_another_file_does_not_reuse()
        {
            var a = Real("a");
            var b = Real("b");
            var link = Path.Combine(_root, "link");
            Use(Path.Combine(b, "test.db"), seed: 2);
            LiteDatabase.ReleaseAllIdle();

            Directory.CreateSymbolicLink(link, a);
            var first = Use(Path.Combine(link, "test.db"), seed: 1);
            first.Parked.Should().BeTrue();
            Directory.Delete(link);
            Directory.CreateSymbolicLink(link, b);

            var second = Use(Path.Combine(link, "test.db"), read: 2);
            second.Should().NotBeSameAs(first, "the same spelling now names another file: b's row 2 is read, not a's row 1");
            first.Disposed.Should().BeFalse("a's participant is another participant; nothing evicted it");
            Use(Path.Combine(a, "test.db")).Should().BeSameAs(first, "a's parked connection is still a's");
        }

        [OneFileFact]
        public void Case_variant_reuses_only_on_a_case_insensitive_volume()
        {
            var real = Real("Real");
            var viaCase = Path.Combine(real, "Test.db");
            var first = Use(viaCase, seed: 1);
            var upper = Path.Combine(_root, "REAL", "TEST.DB");
            // The volume decides: on a case-insensitive one both spellings are the same file.
            var insensitive = File.Exists(upper);

            if (insensitive)
            {
                Use(upper).Should().BeSameAs(first, "on a case-insensitive volume another case names the same file");
                DatabaseFileIdentity.CanonicalPath(upper).Should().Be(DatabaseFileIdentity.CanonicalPath(viaCase));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(upper));
                Count(upper).Should().Be(0, "on a case-sensitive volume another case is another, new file");
                Use(viaCase).Should().BeSameAs(first, "the original spelling still reuses");
            }
        }
    }
}
#endif
