#if !NETFRAMEWORK
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // D-33: the folder, its lock file or the database is replaced on disk while this process has the database open.
    public partial class MacFatAdmission_Tests
    {
        [MacFatStorageFact]
        public async Task A_folder_that_takes_the_name_of_a_renamed_folder_is_not_joined()
        {
            Directory.CreateDirectory(At("data"));
            using (var writer = new LiteDatabase(At(Path.Combine("data", "x.db"))))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Directory.Move(At("data"), At("data-old"));
                Directory.CreateDirectory(At("data"));
                // This process's lock went with the renamed folder: the new one is free, and another process writes in it.
                using var holder = new MvccProcess("direct-host-hold", At(Path.Combine("data", "y.db")), null);
                await holder.Expect("ready", TimeSpan.FromSeconds(60));
                RefusedForAReplacedFolder(() => Use(At(Path.Combine("data", "y.db")), 3));
                RefusedForAReplacedFolder(() => Use(At(Path.Combine("data", "y.db")), 0, readOnly: true));
                await holder.Finish(release: true);
                RefusedForAReplacedFolder(() => Use(At(Path.Combine("data", "z.db")), 1));
                // The renamed folder stays locked.
                await MvccProcess.Run("direct-host-direct-refused", At(Path.Combine("data-old", "x.db")), null, environment: Env());
                writer.GetCollection("docs").Count().Should().Be(1);
            }
            Use(At(Path.Combine("data", "y.db")), 3);
            Use(At(Path.Combine("data-old", "x.db")), 3);
        }

        [MacFatStorageFact]
        public async Task A_folder_whose_lock_file_was_replaced_is_not_joined()
        {
            using (var writer = new LiteDatabase(At("x.db")))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                Directory.Delete(At(".litedb-admission"), true);
                // Same folder, same lock file name, but nobody holds the file the next opener creates.
                using var holder = new MvccProcess("direct-host-hold", At("y.db"), null);
                await holder.Expect("ready", TimeSpan.FromSeconds(60));
                RefusedForAReplacedFolder(() => Use(At("y.db"), 3));
                await holder.Finish(release: true);
                RefusedForAReplacedFolder(() => Use(At("y.db"), 3));
                writer.GetCollection("docs").Count().Should().Be(1);
            }
            Use(At("y.db"), 3);
        }

        private static void RefusedForAReplacedFolder(Action open)
        {
            open.Should().Throw<IOException>().Which.Message.Should().Contain(Rule).And.Contain("renamed, moved or replaced")
                .And.NotContain("another process");
        }

        [MacFatStorageFact]
        public Task An_open_database_deleted_and_copied_back_is_not_taken_for_the_new_file() => Replaced((backup, database) =>
        {
            File.Delete(database);
            File.Copy(backup, database);
        });

        [MacFatStorageFact]
        public Task An_open_database_replaced_by_a_rename_is_not_taken_for_the_new_file() => Replaced((backup, database) =>
            File.Move(backup, database, overwrite: true));

        private async Task Replaced(Action<string, string> replace)
        {
            Use(At("backup.db"), 100);
            using (var writer = new LiteDatabase(At("x.db")))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                writer.Checkpoint();
                replace(At("backup.db"), At("x.db"));
                // The host's file keeps its last name (F_GETPATH), which is now the name of another file. Joining the
                // host would read and write the file that is gone.
                RefusedAsAlias(() => Use(At("x.db"), 2));
                RefusedAsAlias(() => Use(At("x.db"), 0, readOnly: true));
                await MvccProcess.Run("direct-host-direct-refused", At("x.db"), null, environment: Env());
                writer.GetCollection("docs").Count().Should().Be(1);
            }
            using var restored = new LiteDatabase(At("x.db"));
            restored.GetCollection("docs").FindAll().Select(doc => doc["_id"].AsInt32).Should().Equal(100);
        }
    }
}
#endif
