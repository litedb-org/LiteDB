#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// D-32(b): native admission on macOS FAT and exFAT, across processes and across the names of one file. The
    /// storage-matrix CI job runs these on an exFAT and an msdos image (storage-matrix-macos.sh). Every name of the
    /// open file (another Unicode normalization, another case, a new name after a rename) reaches the same admission,
    /// also from a process with invariant globalization, and two processes creating one database admit one.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class MacFatAdmission_Tests : IDisposable
    {
        private const string Nfc = "caf\u00e9.db";
        private const string Nfd = "cafe\u0301.db";
        private static readonly IReadOnlyDictionary<string, string> Invariant =
            new Dictionary<string, string> { ["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1" };
        private readonly string _directory;

        public MacFatAdmission_Tests()
        {
            var root = Environment.GetEnvironmentVariable("LITEDB_STORAGE_DIR");
            if (string.IsNullOrEmpty(root)) return;
            _directory = Path.Combine(root, "litedb-fat-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
        }

        public void Dispose()
        {
            if (_directory == null) return;
            try { Directory.Delete(_directory, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string At(string name) => Path.Combine(_directory, name);

        [MacFatStorageFact]
        public async Task Other_spellings_of_an_open_database_are_refused_also_with_invariant_globalization()
        {
            using var writer = new LiteDatabase(At(Nfc));
            writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            // The volume resolves both normalizations to the one file it stores.
            File.Exists(At(Nfd)).Should().BeTrue();
            Directory.GetFiles(_directory, "*.db").Where(file => !file.EndsWith("-log.db", StringComparison.Ordinal)).Should().HaveCount(1);
            await MvccProcess.Run("direct-host-direct-refused", At(Nfc), null, environment: Invariant);
            await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Invariant);
            await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null);
            await MvccProcess.Run("direct-host-readonly-direct-refused", At(Nfd), null, environment: Invariant);
        }

        [MacFatStorageFact]
        public async Task A_database_created_under_the_decomposed_spelling_with_invariant_globalization_keeps_others_out()
        {
            // The creator's path is the spelling it was given (the file does not exist yet); every later opener's is
            // the name the volume stored. The third round's key folded them only where globalization normalizes.
            using var creator = new MvccProcess("direct-host-hold", At(Nfd), null, environment: Invariant);
            await creator.Expect("ready", TimeSpan.FromSeconds(60));
            Action open = () => { using var db = new LiteDatabase(At(Nfc)); db.GetCollection("docs").Count(); };
            open.Should().Throw<IOException>().Which.Message.Should().Contain("another process holds");
            await MvccProcess.Run("direct-host-direct-refused", At(Nfc), null);
            await MvccProcess.Run("direct-host-readonly-direct-refused", At(Nfd), null);
            await creator.Finish(release: true);
        }

        [MacFatStorageFact]
        public async Task A_case_variant_of_an_open_database_is_refused()
        {
            using var writer = new LiteDatabase(At("Data.db"));
            writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            File.Exists(At("DATA.DB")).Should().BeTrue();
            await MvccProcess.Run("direct-host-direct-refused", At("DATA.DB"), null);
            await MvccProcess.Run("direct-host-direct-refused", At("data.DB"), null, environment: Invariant);
            await MvccProcess.Run("direct-host-readonly-direct-refused", At("DATA.DB"), null);
        }

        [MacFatStorageFact]
        public async Task Renaming_an_open_database_keeps_other_writers_out()
        {
            using (var writer = new LiteDatabase(At("before.db")))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                writer.Checkpoint();
                File.Move(At("before.db"), At("after.db"));
                await MvccProcess.Run("direct-host-direct-refused", At("after.db"), null);
                await MvccProcess.Run("direct-host-readonly-direct-refused", At("after.db"), null, environment: Invariant);
            }
            await MvccProcess.Run("direct-host-direct-open", At("after.db"), null);
        }

        [MacFatStorageFact]
        public async Task Two_processes_creating_one_database_admit_one()
        {
            // Rounds alternate the second creator's spelling and globalization: the same name, or the other
            // normalization in an invariant process (a different path fence, so both creates run at once).
            for (var round = 0; round < 4; round++)
            {
                var name = "race" + round + "-" + Nfc;
                using var first = new MvccProcess("direct-host-create-race", At(name), null);
                using var second = round % 2 == 0
                    ? new MvccProcess("direct-host-create-race", At(name), null)
                    : new MvccProcess("direct-host-create-race", At(name.Replace(Nfc, Nfd)), null, environment: Invariant);
                await first.Expect("waiting");
                await second.Expect("waiting");
                first.Send("go");
                second.Send("go");
                var outcomes = new[] { await first.ReadLine(TimeSpan.FromSeconds(20)), await second.ReadLine(TimeSpan.FromSeconds(20)) };
                outcomes.Should().BeEquivalentTo(new[] { "admitted", "refused" }, "round " + round + " admits exactly one creator");
                first.Send("continue");
                second.Send("continue");
                await first.Expect("done");
                await second.Expect("done");
                await first.Finish();
                await second.Finish();
                Directory.GetFiles(_directory, "race" + round + "-*.db")
                    .Where(file => !file.EndsWith("-log.db", StringComparison.Ordinal)).Should().HaveCount(1);
            }
        }

        [MacFatStorageFact]
        public async Task A_Shared_creator_admits_Shared_peers_under_any_spelling_and_refuses_Direct()
        {
            var shared = new ConnectionString { Filename = At(Nfc), Connection = ConnectionType.Shared, SharedOneFile = false };
            using var creator = new LiteDatabase(shared);
            creator.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 10 });
            await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Invariant);
            await MvccProcess.Run("direct-host-readonly-direct-refused", At("CAF\u00e9.DB"), null);
            // The kernel resolves the other spelling to the stored name, which is the Shared path both claim.
            using var peer = new MvccProcess("direct-host-shared-admission-hold", At(Nfd), null);
            await peer.Expect("ready", TimeSpan.FromSeconds(60));
            creator.GetCollection("docs").Count().Should().Be(2);
            await peer.Finish(release: true);
        }

        [MacFatStorageFact]
        public async Task A_rebuild_keeps_every_spelling_of_the_database_out()
        {
            using (var writer = new LiteDatabase(At(Nfc)))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                writer.Rebuild();
                using (var join = new LiteDatabase(At(Nfc))) join.GetCollection("docs").Count().Should().Be(1);
                await MvccProcess.Run("direct-host-direct-refused", At(Nfc), null);
                await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Invariant);
                await MvccProcess.Run("direct-host-direct-refused", At("CAF\u00e9.DB"), null);
                writer.Rebuild();
                await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Invariant);
            }
            // The database's collation is the parent's culture, which a process with invariant globalization cannot load.
            await MvccProcess.Run("direct-host-direct-open", At(Nfd), null);
        }
    }

    /// <summary>Runs only in the macOS storage-matrix sessions on an exFAT or msdos (FAT) image.</summary>
    public sealed class MacFatStorageFactAttribute : FactAttribute
    {
        public MacFatStorageFactAttribute()
        {
            var fs = Environment.GetEnvironmentVariable("LITEDB_STORAGE_FS");
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LITEDB_STORAGE_DIR")) ||
                !RuntimeInformation.IsOSPlatform(OSPlatform.OSX) || (fs != "exfat" && fs != "msdos"))
                Skip = "macOS FAT storage-matrix test: set LITEDB_STORAGE_DIR and LITEDB_STORAGE_FS=exfat or msdos (CI storage-matrix job).";
        }
    }
}
#endif
