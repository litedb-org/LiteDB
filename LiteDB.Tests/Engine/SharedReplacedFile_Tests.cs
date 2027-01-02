#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using FluentAssertions;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The database file is replaced or deleted while a Shared connection is open. 5.0.21 opened the file for every
    /// operation and went on with the new one. An engine that is kept between operations must not confirm a write
    /// that goes to the old file, where nobody will ever see it.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class SharedReplacedFile_Tests : IDisposable
    {
        private const string Refused = "*was replaced, moved or deleted while a Shared connection had it open*";
        private static bool Windows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "shared-replaced-" + Guid.NewGuid().ToString("N"));
        private string Database => Path.Combine(_directory, "x.db");
        private string Backup => Path.Combine(_directory, "backup.db");

        public SharedReplacedFile_Tests() { Directory.CreateDirectory(_directory); }

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle();
            Directory.Delete(_directory, true);
        }

        public static TheoryData<string> Changes => Windows
            ? new TheoryData<string> { "delete", "move" } // Windows refuses a rename over an open file
            : new TheoryData<string> { "delete", "move", "replace", "move-and-replace" };

        private void Change(string change)
        {
            if (change == "delete") File.Delete(this.Database);
            if (change.StartsWith("move")) File.Move(this.Database, this.Database + ".old");
            if (change.EndsWith("replace")) File.Move(this.Backup, this.Database, overwrite: true);
        }

        private bool Replaces(string change) => change.EndsWith("replace");

        private void MakeBackup() { using var db = new LiteDatabase(this.Backup); Put(db, 1, 100); }

        private LiteDatabase Shared(string options = "") => new LiteDatabase("Connection=Shared;Filename=" + this.Database + ";" + options);

        private static void Put(ILiteDatabase db, int from, int count) =>
            db.GetCollection("docs").Upsert(Enumerable.Range(from, count).Select(id => new BsonDocument { ["_id"] = id }));

        private static int Count(ILiteDatabase db, int from, int count) =>
            db.GetCollection("docs").Find(Query.Between("_id", from, from + count - 1)).Count();

        /// <summary>
        /// The log of the file that is gone stays at the path. It is the only copy of its commits, so it is refused
        /// beside another file and never cut (D-44). The user moves it away.
        /// </summary>
        private void MoveLeftoverLog(Action open)
        {
            var log = Path.Combine(_directory, "x-log.db");
            var bytes = TempFile.ReadAllBytesShared(log);
            FluentActions.Invoking(open).Should().Throw<LiteException>().WithMessage("Cannot open this database:*'x-log.db'*move it to a safe place*")
                .Which.ErrorCode.Should().Be(LiteException.INVALID_DATABASE);
            TempFile.ReadAllBytesShared(log).Should().Equal(bytes);
            File.Move(log, Path.Combine(_directory, "leftover-" + Guid.NewGuid().ToString("N") + ".log"));
        }

        /// <summary>The path holds what the change put there, and the refused connection left it alone.</summary>
        private void RequireOutcome(string change, bool leftoverCommits = true)
        {
            File.Exists(this.Database).Should().Be(this.Replaces(change), "the old connection creates nothing");
            if (leftoverCommits) this.MoveLeftoverLog(() => { using var refused = this.Shared(); Count(refused, 1, 100); });
            using var db = this.Shared();
            Count(db, 1, 100).Should().Be(this.Replaces(change) ? 100 : 0);
            Count(db, 5000, 2000).Should().Be(0);
            Put(db, 9000, 30);
            Count(db, 9000, 30).Should().Be(30);
        }

        [OneFileTheory, MemberData(nameof(Changes))]
        public void A_kept_connection_refuses_to_write(string change)
        {
            this.MakeBackup();
            using (var db = this.Shared())
            {
                Put(db, 5000, 20);
                this.Change(change);
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    FluentActions.Invoking(() => Put(db, 5100, 30)).Should().Throw<IOException>().WithMessage(Refused);
                    FluentActions.Invoking(() => db.Checkpoint()).Should().Throw<IOException>().WithMessage(Refused);
                    FluentActions.Invoking(() => db.BeginTrans()).Should().Throw<IOException>().WithMessage(Refused);
                }
            }
            this.RequireOutcome(change);
        }

        [OneFileTheory, MemberData(nameof(Changes))]
        public void A_connection_that_rebuilt_the_file_refuses_to_write(string change)
        {
            this.MakeBackup();
            using (var db = this.Shared())
            {
                Put(db, 5000, 20);
                db.Rebuild();
                Put(db, 5050, 20);
                db.Checkpoint();
                this.Change(change);
                FluentActions.Invoking(() => Put(db, 5100, 30)).Should().Throw<IOException>().WithMessage(Refused);
                FluentActions.Invoking(() => db.Checkpoint()).Should().Throw<IOException>().WithMessage(Refused);
            }
            var log = new FileInfo(Path.Combine(_directory, "x-log.db"));
            if (log.Exists) log.Length.Should().Be(0, "the checkpoint emptied the log, and the refused calls wrote nothing");
            this.RequireOutcome(change, leftoverCommits: false);
        }

        [OneFileTheory, MemberData(nameof(Changes))]
        public void An_open_transaction_does_not_commit(string change)
        {
            this.MakeBackup();
            using (var db = this.Shared())
            {
                Put(db, 5000, 20);
                db.BeginTrans().Should().BeTrue();
                Put(db, 5100, 30);
                this.Change(change);
                FluentActions.Invoking(() => db.Commit()).Should().Throw<IOException>().WithMessage(Refused);
                db.Rollback().Should().BeFalse();
            }
            this.RequireOutcome(change);
        }

        [OneFileTheory, MemberData(nameof(Changes))]
        public void An_open_transaction_handle_does_not_commit(string change)
        {
            this.MakeBackup();
            using (var db = this.Shared())
            {
                Put(db, 5000, 20);
                using var transaction = db.BeginTransaction();
                transaction.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 5100 });
                this.Change(change);
                FluentActions.Invoking(() => transaction.Commit()).Should().Throw<IOException>().WithMessage(Refused);
                transaction.State.Should().Be(LiteTransactionState.Failed);
            }
            this.RequireOutcome(change);
        }

        [OneFileTheory, MemberData(nameof(Changes))]
        public void Dispose_leaves_the_files_at_the_path_alone(string change)
        {
            this.MakeBackup();
            using (var db = this.Shared())
            {
                Put(db, 5000, 20);
                this.Change(change);
            }
            this.RequireOutcome(change);
        }

        // A warm read looks at mapped memory only: it goes on with the old state until the cache looks at the path.
        [OneFileTheory, MemberData(nameof(Changes))]
        public void Reads_end_with_the_same_refusal(string change)
        {
            this.MakeBackup();
            using (var db = this.Shared())
            {
                Put(db, 5000, 20);
                Count(db, 5000, 20).Should().Be(20);
                Count(db, 5000, 20).Should().Be(20);
                this.Change(change);
                Exception refusal = null;
                var waited = Stopwatch.StartNew();
                while (refusal == null && waited.Elapsed < TimeSpan.FromSeconds(30))
                {
                    try { Count(db, 5000, 20).Should().Be(20, "a read sees the old database or is refused"); }
                    catch (IOException error) { refusal = error; }
                }
                refusal.Should().NotBeNull();
                refusal.Message.Should().Match(Refused);
            }
            this.RequireOutcome(change);
        }

        [Theory, MemberData(nameof(Changes))]
        public void Legacy_Shared_goes_on_with_the_file_at_the_path(string change)
        {
            this.MakeBackup();
            using (var db = this.Shared("Shared One File=false"))
            {
                Put(db, 5000, 20);
                this.Change(change);
                this.MoveLeftoverLog(() => Put(db, 9000, 30));
                Put(db, 9000, 30);
                Count(db, 9000, 30).Should().Be(30);
                Count(db, 1, 100).Should().Be(this.Replaces(change) ? 100 : 0);
                // Its native admission is on that file too.
                FluentActions.Invoking(() => new LiteDatabase(this.Database)).Should().Throw<IOException>().WithMessage("*admission refused*");
            }
            using var again = new LiteDatabase(this.Database);
            Count(again, 9000, 30).Should().Be(30);
        }

        // A backup tool can link the file for a moment. That is still the same file.
        [Fact]
        public void A_second_link_is_not_a_replacement()
        {
            if (Windows) return;
            using var db = this.Shared();
            Put(db, 5000, 20);
            using (var process = Process.Start("ln", new[] { this.Database, this.Database + ".link" })) process.WaitForExit();
            Put(db, 5100, 30);
            File.Delete(this.Database + ".link");
            Count(db, 5000, 200).Should().Be(50);
        }
    }
}
#endif
