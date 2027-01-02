using System;
using System.IO;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// D-23: the opt-in (Admission=unsafe-shared-storage) also covers the file a rebuild builds next to the database.
    /// Real storage has one class for the whole directory, so these tests force it there, not only for the database.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class UnsafeSharedStorageRebuild_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-unsafe-rebuild-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public UnsafeSharedStorageRebuild_Tests() => Directory.CreateDirectory(_directory);
        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        private IDisposable NetworkStorage() =>
            AdmissionTestHooks.VolumeUnder(Path.GetDirectoryName(DatabaseFileIdentity.CanonicalPath(Filename)), StorageClass.Network, "nfs4");

        private ConnectionString OptIn(ConnectionType connection = ConnectionType.Direct) =>
            new ConnectionString { Filename = Filename, Connection = connection, Admission = AdmissionMode.UnsafeSharedStorage };

        [Theory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Rebuild_works_with_the_opt_in(ConnectionType connection)
        {
            using (NetworkStorage())
            {
                using (var db = new LiteDatabase(OptIn(connection)))
                {
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                    db.Rebuild();
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                }
                using var cold = new LiteDatabase(OptIn(connection));
                cold.GetCollection("docs").Count().Should().Be(2);
            }
        }

        [Fact]
        public void Auto_rebuild_works_with_the_opt_in()
        {
            using (var db = new LiteDatabase(Filename)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var bytes = File.ReadAllBytes(Filename);
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            PageChecksum.Write(new BufferSlice(bytes, 0, Constants.PAGE_SIZE));
            File.WriteAllBytes(Filename, bytes);
            var settings = OptIn();
            settings.AutoRebuild = true;
            using (NetworkStorage())
            using (var db = new LiteDatabase(settings))
                db.GetCollection("docs").Count().Should().Be(1);
            Directory.GetFiles(_directory, "*backup*").Should().NotBeEmpty();
        }

        [Fact]
        public void Upgrade_of_a_v4_file_works_with_the_opt_in()
        {
            File.Copy(TestResource.GetPath("v4.db"), Filename);
            var settings = OptIn();
            settings.Upgrade = true;
            using (NetworkStorage())
            using (var db = new LiteDatabase(settings))
                db.GetCollectionNames().Should().NotBeEmpty();
            Directory.GetFiles(_directory, "*backup*").Should().NotBeEmpty();
        }
    }
}
