using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Windows RAM disk drivers such as ImDisk do not register with the mount manager: Windows then has no path name for
    /// an open file (GetFinalPathNameByHandleW fails with error 1). The full path stands for it, and the file identity
    /// still keys the native lock. LITEDB_RAMDISK_DIR names a directory on a real one; otherwise a test hook answers.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class WindowsRamDisk_Tests : IDisposable
    {
        private static readonly string Real = Environment.GetEnvironmentVariable("LITEDB_RAMDISK_DIR");
        private readonly string _directory = Path.Combine(string.IsNullOrEmpty(Real) ? Path.GetTempPath() : Real, "litedb-ramdisk-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public WindowsRamDisk_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle(); // Windows deletes no file that a lingering Shared engine keeps open
            Directory.Delete(_directory, true);
        }

        // Before: "Canonical database path failed (native error 1)" in every mode, also with the opt-in.
        [Theory]
        [InlineData("")]
        [InlineData("Admission=unsafe-shared-storage")]
        [InlineData("Connection=Shared")]
        [InlineData("Connection=Shared;Shared One File=false")]
        public void A_drive_without_path_names_works_with_native_admission(string options)
        {
            if (!DatabaseFileIdentity.Windows) return;
            using var hook = string.IsNullOrEmpty(Real) ? AdmissionTestHooks.NoFinalPath(_directory) : null;
            var connection = "Filename=" + Filename + ";" + options;
            using (var db = new LiteDatabase(connection))
            using (var second = new LiteDatabase(connection))
            {
                for (var id = 1; id <= 20; id++) (id % 2 == 0 ? db : second).GetCollection("docs").Insert(new BsonDocument { ["_id"] = id });
                db.GetCollection("$database").FindAll().Single()["nativeAdmission"].AsString.Should().Be("on");
                var other = options.Contains("Shared;") || options.EndsWith("Shared") ? "" : ";Connection=Shared";
                Action mixed = () => { using var refused = new LiteDatabase("Filename=" + Filename + other); refused.GetCollection("docs").Count(); };
                mixed.Should().Throw<IOException>("the file identity still keys the lock");
            }
            using (var db = new LiteDatabase(connection))
            {
                db.Rebuild();
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 21 });
            }
            using (var cold = new LiteDatabase(connection)) cold.GetCollection("docs").Count().Should().Be(21);
        }
    }
}
