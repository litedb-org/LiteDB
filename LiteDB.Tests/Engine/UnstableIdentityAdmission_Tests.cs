#if !NETFRAMEWORK
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// FAT and exFAT get native admission (D-23), but a rename can change their file IDs. The registry entry is
    /// keyed by the file's identity, which its descriptor pins; a rebuild rekeys it by the identity of the file
    /// now at the live path. The volume class is forced for the whole directory, so the rebuild candidate is
    /// FAT as well (RealStorageAdmission_Tests repeats this on real exFAT and vfat mounts).
    /// </summary>
    [Collection("DirectProcessHost")]
    public class UnstableIdentityAdmission_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-fat-admission-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public UnstableIdentityAdmission_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        // Before: the rebuild rekeyed a path-keyed entry under the rebuild candidate's path, so every later open
        // in this process missed the entry and was refused by its own lock as "another process".
        [Fact]
        public async Task Facades_join_after_a_rebuild_and_other_processes_stay_excluded()
        {
            using var fat = AdmissionTestHooks.VolumeUnder(DatabaseFileIdentity.CanonicalPath(_directory), StorageClass.Native, "vfat");
            using (var writer = new LiteDatabase(Filename))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Info(writer)["nativeAdmission"].AsString.Should().Be("on");
                writer.Rebuild();
                using (var join = new LiteDatabase(Filename))
                    join.GetCollection("docs").Count().Should().Be(1);
                writer.Rebuild();
                using (var again = new LiteDatabase(Filename))
                    again.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                await MvccProcess.Run("direct-host-direct-refused", Filename, null);
            }
            using var reopened = new LiteDatabase(Filename);
            reopened.GetCollection("docs").Count().Should().Be(2);
        }

        // A Shared rebuild followed by a Direct open in the same process names this process, not another one.
        [Fact]
        public void A_conflicting_open_after_a_shared_rebuild_names_this_process()
        {
            using var fat = AdmissionTestHooks.VolumeUnder(DatabaseFileIdentity.CanonicalPath(_directory), StorageClass.Native, "vfat");
            using var shared = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = false });
            shared.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            shared.Rebuild();
            Action direct = () => { using var db = new LiteDatabase(Filename); };
            direct.Should().Throw<IOException>().Which.Message.Should().Contain("this process").And.NotContain("another process");
            shared.GetCollection("docs").Count().Should().Be(1);
        }

        private static BsonDocument Info(LiteDatabase db) => db.GetCollection("$database").FindAll().Single();
    }
}
#endif
