#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// D-33 (owner): on macOS FAT and exFAT native admission is per directory, one writer per folder. The
    /// storage-matrix CI job runs these on an exFAT and an msdos image (storage-matrix-macos.sh). Every refusal must
    /// name the rule and be a lock conflict, never a wait that ran out: the children require the rule
    /// (LITEDB_HARNESS_REFUSAL) and reject busy, retry and timeout refusals, and this process times its own.
    /// </summary>
    [Collection("DirectProcessHost")]
    public partial class MacFatAdmission_Tests : IDisposable
    {
        private const string Nfc = "caf\u00e9.db";
        private const string Nfd = "cafe\u0301.db";
        private const string Rule = NativeAdmission.FolderRule;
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

        private string[] Databases(string pattern = "*.db") =>
            Directory.GetFiles(_directory, pattern).Where(file => !file.EndsWith("-log.db", StringComparison.Ordinal)).ToArray();

        /// <summary>A child that must be refused for the folder rule; optionally with invariant globalization.</summary>
        private static IReadOnlyDictionary<string, string> Env(bool invariant = false)
        {
            var environment = new Dictionary<string, string> { ["LITEDB_HARNESS_REFUSAL"] = Rule };
            if (invariant) environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
            return environment;
        }

        // This process's refusal: at once, for the rule, because another process holds the directory.
        private static void RefusedForTheFolder(Action open)
        {
            var clock = Stopwatch.StartNew();
            var error = open.Should().Throw<IOException>().Which;
            clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "a lock conflict refuses at once; only a wait would take longer");
            error.Message.Should().Contain(Rule).And.Contain("another process holds")
                .And.NotContainAny("retry", "busy", "timed out", "timeout");
        }

        private static void Use(string filename, int id, bool readOnly = false)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = filename, ReadOnly = readOnly });
            if (!readOnly) db.GetCollection("docs").Upsert(new BsonDocument { ["_id"] = id });
            db.GetCollection("docs").Count();
        }

        [MacFatStorageFact]
        public async Task Two_writers_in_one_folder_are_refused_for_the_same_and_for_another_database()
        {
            Use(At("other.db"), 1);
            using (var holder = new MvccProcess("direct-host-hold", At("held.db"), null))
            {
                await holder.Expect("ready", TimeSpan.FromSeconds(60));
                RefusedForTheFolder(() => Use(At("held.db"), 3));
                RefusedForTheFolder(() => Use(At("other.db"), 3));
                RefusedForTheFolder(() => Use(At("new.db"), 3));
                RefusedForTheFolder(() => Use(At("other.db"), 0, readOnly: true));
                await MvccProcess.Run("direct-host-direct-refused", At("held.db"), null, environment: Env());
                await MvccProcess.Run("direct-host-direct-refused", At("other.db"), null, environment: Env());
                await MvccProcess.Run("direct-host-shared-refused", At("other.db"), null, environment: Env());
                await MvccProcess.Run("direct-host-readonly-direct-refused", At("other.db"), null, environment: Env());
                await holder.Finish(release: true);
            }
            Use(At("other.db"), 3);
            Use(At("held.db"), 3);
        }

        [MacFatStorageFact]
        public async Task One_process_writes_several_databases_of_a_folder_and_keeps_other_processes_out()
        {
            Use(At("reference.db"), 1);
            var first = new LiteDatabase(At("first.db"));
            var second = new LiteDatabase(At("second.db"));
            try
            {
                first.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                second.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                using var reference = new LiteDatabase(new ConnectionString { Filename = At("reference.db"), ReadOnly = true });
                reference.GetCollection("docs").Count().Should().Be(1);
                await MvccProcess.Run("direct-host-direct-refused", At("third.db"), null, environment: Env());
                await MvccProcess.Run("direct-host-readonly-direct-refused", At("reference.db"), null, environment: Env());
                first.Dispose();
                second.Dispose();
                // Only a read-only database is open here now: the directory's admission is shared again (D-24).
                await MvccProcess.Run("direct-host-readonly-direct-open", At("reference.db"), null);
                await MvccProcess.Run("direct-host-readonly-direct-open", At("first.db"), null);
                await MvccProcess.Run("direct-host-direct-refused", At("first.db"), null, environment: Env());
            }
            finally
            {
                first.Dispose();
                second.Dispose();
            }
            await MvccProcess.Run("direct-host-direct-open", At("first.db"), null);
        }

        [MacFatStorageFact]
        public async Task Read_only_openers_of_a_folder_coexist_and_keep_writers_out()
        {
            Use(At("a.db"), 1);
            Use(At("b.db"), 1);
            using var reader = new MvccProcess("direct-host-readonly-hold", At("a.db"), null);
            (await reader.ReadLine(TimeSpan.FromSeconds(60))).Should().Be("ready 1");
            using (var a = new LiteDatabase(new ConnectionString { Filename = At("a.db"), ReadOnly = true }))
            using (var b = new LiteDatabase(new ConnectionString { Filename = At("b.db"), ReadOnly = true }))
            {
                a.GetCollection("docs").Count().Should().Be(1);
                b.GetCollection("docs").Count().Should().Be(1);
                await MvccProcess.Run("direct-host-readonly-direct-open", At("b.db"), null);
                await MvccProcess.Run("direct-host-direct-refused", At("b.db"), null, environment: Env());
                await MvccProcess.Run("direct-host-shared-refused", At("b.db"), null, environment: Env());
                // A writer of another database joins this process's admission of the directory: refused while
                // another process reads in it, and the read-only databases stay open.
                RefusedForTheFolder(() => Use(At("c.db"), 1));
                b.GetCollection("docs").Count().Should().Be(1);
            }
            reader.Send("release");
            (await reader.ReadLine(TimeSpan.FromSeconds(20))).Should().Be("after 1");
            await reader.Expect("done");
            await reader.Finish();
            Use(At("c.db"), 1);
        }

        [MacFatStorageFact]
        public async Task Other_spellings_of_an_open_database_are_refused_also_with_invariant_globalization()
        {
            using var writer = new LiteDatabase(At(Nfc));
            writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            // The volume resolves both normalizations to the one file it stores.
            File.Exists(At(Nfd)).Should().BeTrue();
            Databases().Should().HaveCount(1);
            // This process keys the database by the stored name: the other spelling joins the same host.
            using (var join = new LiteDatabase(At(Nfd))) join.GetCollection("docs").Count().Should().Be(1);
            await MvccProcess.Run("direct-host-direct-refused", At(Nfc), null, environment: Env(invariant: true));
            await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Env(invariant: true));
            await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Env());
            await MvccProcess.Run("direct-host-readonly-direct-refused", At(Nfd), null, environment: Env(invariant: true));
        }

        [MacFatStorageFact]
        public async Task A_database_created_under_the_decomposed_spelling_with_invariant_globalization_keeps_others_out()
        {
            using var creator = new MvccProcess("direct-host-hold", At(Nfd), null, environment: Invariant);
            await creator.Expect("ready", TimeSpan.FromSeconds(60));
            RefusedForTheFolder(() => Use(At(Nfc), 3));
            await MvccProcess.Run("direct-host-direct-refused", At(Nfc), null, environment: Env());
            await MvccProcess.Run("direct-host-readonly-direct-refused", At(Nfd), null, environment: Env());
            await creator.Finish(release: true);
        }

        [MacFatStorageFact]
        public async Task A_case_variant_of_an_open_database_is_refused()
        {
            using var writer = new LiteDatabase(At("Data.db"));
            writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            File.Exists(At("DATA.DB")).Should().BeTrue();
            using (var join = new LiteDatabase(At("data.db"))) join.GetCollection("docs").Count().Should().Be(1);
            await MvccProcess.Run("direct-host-direct-refused", At("DATA.DB"), null, environment: Env());
            await MvccProcess.Run("direct-host-direct-refused", At("data.DB"), null, environment: Env(invariant: true));
            await MvccProcess.Run("direct-host-readonly-direct-refused", At("DATA.DB"), null, environment: Env());
        }

        [MacFatStorageFact]
        public async Task Renaming_an_open_database_keeps_other_writers_out()
        {
            using (var writer = new LiteDatabase(At("before.db")))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                writer.Checkpoint();
                File.Move(At("before.db"), At("after.db"));
                await MvccProcess.Run("direct-host-direct-refused", At("after.db"), null, environment: Env());
                await MvccProcess.Run("direct-host-readonly-direct-refused", At("after.db"), null, environment: Env(invariant: true));
                await MvccProcess.Run("direct-host-direct-refused", At("before.db"), null, environment: Env());
                // In this process the new name is another path of the open file: refused as an alias, never a
                // second host of one file.
                Action alias = () => Use(At("after.db"), 2);
                alias.Should().Throw<IOException>().Which.Message.Should().Contain("database alias");
            }
            await MvccProcess.Run("direct-host-direct-open", At("after.db"), null);
        }

        [MacFatStorageFact]
        public async Task A_database_that_grows_after_its_creation_keeps_other_writers_out()
        {
            // macOS 15 FAT32 can keep a written file's provisional ID and give it another one later, while it is open
            // (fourth review, B1): no admission may depend on a file ID there.
            using var creator = new MvccProcess("direct-host-grow-hold", At("grown.db"), null);
            await creator.Expect("ready", TimeSpan.FromSeconds(60));
            await MvccProcess.Run("direct-host-direct-refused", At("grown.db"), null, environment: Env());
            await MvccProcess.Run("direct-host-readonly-direct-refused", At("grown.db"), null, environment: Env());
            await MvccProcess.Run("direct-host-shared-refused", At("grown.db"), null, environment: Env());
            RefusedForTheFolder(() => Use(At("grown.db"), 1));
            await creator.Finish(release: true);
        }

        // In-process alias refusal: never a second host of one file, never a new file under the old name.
        private static void RefusedAsAlias(Action open)
        {
            var error = open.Should().Throw<IOException>().Which;
            error.Message.Should().Contain("database alias").And.NotContain("another process");
        }

        [MacFatStorageFact]
        public async Task Reopening_the_old_name_of_a_renamed_open_database_is_refused_and_creates_nothing()
        {
            using (var writer = new LiteDatabase(At("before.db")))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                File.Move(At("before.db"), At("after.db"));
                // The host is keyed by the old name; it now writes the file called after.db.
                RefusedAsAlias(() => Use(At("before.db"), 2));
                File.Exists(At("before.db")).Should().BeFalse("a refused open creates nothing");
                writer.GetCollection("docs").Count().Should().Be(1);
                await MvccProcess.Run("direct-host-direct-refused", At("before.db"), null, environment: Env());
            }
            Databases().Select(Path.GetFileName).Should().BeEquivalentTo(new[] { "after.db", "before.db" },
                "only the refused child's create is left: an empty before.db");
        }

        [MacFatStorageFact]
        public async Task An_open_database_moved_to_another_folder_gets_no_second_host()
        {
            Directory.CreateDirectory(At("a"));
            Directory.CreateDirectory(At("b"));
            using (var writer = new LiteDatabase(At(Path.Combine("a", "moved.db"))))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                File.Move(At(Path.Combine("a", "moved.db")), At(Path.Combine("b", "moved.db")));
                // The new folder's lock file is not the one this process holds: only the open file's name tells.
                RefusedAsAlias(() => Use(At(Path.Combine("b", "moved.db")), 2));
                RefusedAsAlias(() => Use(At(Path.Combine("a", "moved.db")), 2));
                File.Exists(At(Path.Combine("a", "moved.db"))).Should().BeFalse();
                writer.GetCollection("docs").Count().Should().Be(1);
            }
            await MvccProcess.Run("direct-host-direct-open", At(Path.Combine("b", "moved.db")), null);
        }

        [MacFatStorageFact]
        public async Task An_open_database_renamed_to_the_other_normalization_gets_no_second_host()
        {
            Directory.CreateDirectory(At("a"));
            Directory.CreateDirectory(At("b"));
            using (var writer = new LiteDatabase(At(Path.Combine("a", Nfc))))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                // Into another folder under the decomposed spelling, then opened under either spelling.
                File.Move(At(Path.Combine("a", Nfc)), At(Path.Combine("b", Nfd)));
                RefusedAsAlias(() => Use(At(Path.Combine("b", Nfc)), 2));
                RefusedAsAlias(() => Use(At(Path.Combine("b", Nfd)), 2));
                // Back into the first folder under the other spelling of a new name.
                File.Move(At(Path.Combine("b", Nfd)), At(Path.Combine("a", "renamed-" + Nfd)));
                RefusedAsAlias(() => Use(At(Path.Combine("a", "renamed-" + Nfc)), 2));
                writer.GetCollection("docs").Count().Should().Be(1);
                await MvccProcess.Run("direct-host-direct-refused", At(Path.Combine("a", "renamed-" + Nfc)), null, environment: Env());
            }
            await MvccProcess.Run("direct-host-direct-open", At(Path.Combine("a", "renamed-" + Nfc)), null);
        }

        [MacFatStorageFact]
        public void A_database_created_under_a_spelling_the_volume_does_not_store_has_one_host()
        {
            // Created under the decomposed spelling; the volume may store the name in another form. A later open in
            // this process under the other spelling joins the same host, or is refused: never a second host.
            using var creator = new LiteDatabase(At(Nfd));
            creator.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var stored = Path.GetFileName(Databases().Single());
            Exception refused = null;
            try
            {
                using var other = new LiteDatabase(At(Nfc));
                other.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            }
            catch (IOException error) { refused = error; }
            catch (LiteException error) { refused = error; }
            if (refused == null) creator.GetCollection("docs").Count().Should().Be(2, "the other spelling joined the same host (stored: " + stored + ")");
            else
            {
                refused.Message.Should().ContainAny("database alias", "Incompatible Direct engine settings");
                creator.GetCollection("docs").Count().Should().Be(1);
            }
            Console.WriteLine("created NFD, stored " + (stored == Nfc ? "NFC" : stored == Nfd ? "NFD" : stored) +
                ", other spelling " + (refused == null ? "joined" : "refused: " + refused.Message));
        }

        [MacFatStorageFact]
        public async Task Two_processes_creating_databases_in_one_folder_admit_one()
        {
            // Rounds 0 to 3 create one database (the same name, or the other normalization in an invariant process),
            // rounds 4 and 5 two different databases of the folder. Direct opens take no path fence: only the
            // directory's lock file orders them.
            for (var round = 0; round < 6; round++)
            {
                var name = "race" + round + "-" + Nfc;
                var other = round >= 4 ? "race" + round + "-other.db" : round % 2 == 0 ? name : name.Replace(Nfc, Nfd);
                using var first = new MvccProcess("direct-host-create-race", At(name), null, environment: Env());
                using var second = new MvccProcess("direct-host-create-race", At(other), null, environment: Env(invariant: round % 2 == 1));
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
                if (round < 4) Databases("race" + round + "-*.db").Should().HaveCount(1);
            }
        }

        [MacFatStorageFact]
        public async Task A_Shared_database_admits_its_peers_under_any_spelling_and_is_alone_in_its_folder()
        {
            Use(At("other.db"), 1);
            var shared = new ConnectionString { Filename = At(Nfc), Connection = ConnectionType.Shared, SharedOneFile = false };
            using var creator = new LiteDatabase(shared);
            creator.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 10 });
            await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Env(invariant: true));
            await MvccProcess.Run("direct-host-readonly-direct-refused", At("CAF\u00e9.DB"), null, environment: Env());
            // Another database of the folder: another path on the directory's lock file.
            await MvccProcess.Run("direct-host-shared-refused", At("other.db"), null, environment: Env());
            await MvccProcess.Run("direct-host-direct-refused", At("other.db"), null, environment: Env());
            Action local = () => Use(At("other.db"), 2);
            local.Should().Throw<IOException>().Which.Message.Should().Contain(Rule).And.Contain("Shared");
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
                using (var join = new LiteDatabase(At(Nfd))) join.GetCollection("docs").Count().Should().Be(1);
                await MvccProcess.Run("direct-host-direct-refused", At(Nfc), null, environment: Env());
                await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Env(invariant: true));
                await MvccProcess.Run("direct-host-direct-refused", At("CAF\u00e9.DB"), null, environment: Env());
                writer.Rebuild();
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                using (var join = new LiteDatabase(At("CAF\u00e9.DB"))) join.GetCollection("docs").Count().Should().Be(2);
                await MvccProcess.Run("direct-host-direct-refused", At(Nfd), null, environment: Env(invariant: true));
            }
            // The database's collation is the parent's culture, which a process with invariant globalization cannot load.
            await MvccProcess.Run("direct-host-direct-open", At(Nfd), null);
        }

        [MacFatStorageFact]
        public async Task A_failed_rebuild_keeps_the_folder_and_the_connection()
        {
            using (var writer = new LiteDatabase(At("failed.db")))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                var rows = 1;
                foreach (var phases in new[] { new[] { "after-temp-install" }, new[] { "after-temp-install", "before-source-rollback" } })
                {
                    RealStorageAdmission_Tests.FailedRebuild(writer, phases);
                    writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = ++rows });
                    using (var join = new LiteDatabase(At("failed.db"))) join.GetCollection("docs").Count().Should().Be(rows);
                    await MvccProcess.Run("direct-host-direct-refused", At("failed.db"), null, environment: Env());
                }
            }
            await MvccProcess.Run("direct-host-direct-open", At("failed.db"), null);
        }

        [MacFatStorageFact]
        public void A_rebuild_leaves_a_foreign_file_at_the_path_alone()
        {
            using (var other = new LiteDatabase(At("foreign.db"))) other.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 100 });
            var foreign = File.ReadAllBytes(At("foreign.db"));
            using (var writer = new LiteDatabase(At("replaced.db")))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                File.Move(At("replaced.db"), At("moved.db"));
                File.WriteAllBytes(At("replaced.db"), foreign);
                Record.Exception(() => writer.Rebuild()).Should().NotBeNull();
                File.ReadAllBytes(At("replaced.db")).Should().Equal(foreign);
            }
            File.ReadAllBytes(At("replaced.db")).Should().Equal(foreign);
        }

        [MacFatStorageFact]
        public async Task A_Shared_rebuild_keeps_the_folder_and_admits_peers_after()
        {
            var shared = new ConnectionString { Filename = At("shared.db"), Connection = ConnectionType.Shared, SharedOneFile = false };
            using var creator = new LiteDatabase(shared);
            creator.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 10 });
            creator.Rebuild();
            await MvccProcess.Run("direct-host-direct-refused", At("shared.db"), null, environment: Env());
            await MvccProcess.Run("direct-host-shared-refused", At("other.db"), null, environment: Env());
            using var peer = new MvccProcess("direct-host-shared-admission-hold", At("SHARED.DB"), null);
            await peer.Expect("ready", TimeSpan.FromSeconds(60));
            creator.GetCollection("docs").Count().Should().Be(2);
            await peer.Finish(release: true);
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
