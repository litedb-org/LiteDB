#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A connection has a database open that was replaced or deleted. The file now at the path is another one, so its
    /// native admission does not meet the old one, but both would use one WAL. One process never has both.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class ReplacedFileOwners_Tests : IDisposable
    {
        private const string Refused = "Database admission refused: this process still has the database open*replaced, moved or deleted while it was open*";
        private static bool Windows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "replaced-owners-" + Guid.NewGuid().ToString("N"));
        private string Database => Path.Combine(_directory, "x.db");

        public ReplacedFileOwners_Tests() { Directory.CreateDirectory(_directory); }

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle();
            Directory.Delete(_directory, true);
        }

        private LiteDatabase Open(string options) => new LiteDatabase("Filename=" + this.Database + ";" + options);

        private static void Put(ILiteDatabase db, int from, int count) =>
            db.GetCollection("docs").Upsert(Enumerable.Range(from, count).Select(id => new BsonDocument { ["_id"] = id }));

        private static int Count(ILiteDatabase db, int from, int count) =>
            db.GetCollection("docs").Find(Query.Between("_id", from, from + count - 1)).Count();

        private void MakeBackup(string name) { using var db = new LiteDatabase(Path.Combine(_directory, name)); Put(db, 1, 100); }

        private void Replace(string backup)
        {
            if (Windows) { File.Delete(this.Database); File.Move(Path.Combine(_directory, backup), this.Database); }
            else File.Move(Path.Combine(_directory, backup), this.Database, overwrite: true);
        }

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

        private const string Direct = "", OneFile = "Connection=Shared", Legacy = "Connection=Shared;Shared One File=false";

        /// <summary>Without mapped Shared (x86) both are legacy connections, which follow the path together: see below.</summary>
        private static bool BothLegacy(string first, string second) =>
            !SharedMemoryAuthority.IsPlatformQualified && first != Direct && second != Direct;

        [Theory]
        [InlineData(Direct, Direct)]
        [InlineData(Direct, OneFile)]
        [InlineData(Direct, Legacy)]
        [InlineData(OneFile, Direct)]
        [InlineData(OneFile, OneFile)]
        [InlineData(OneFile, Legacy)]
        [InlineData(Legacy, Direct)]
        [InlineData(Legacy, OneFile)]
        public void A_second_owner_of_the_path_is_refused(string first, string second)
        {
            if (Windows && first == Direct) return; // Windows keeps a file that Direct has open
            if (BothLegacy(first, second)) return;
            this.MakeBackup("b.db");
            using (var old = this.Open(first))
            {
                Put(old, 5000, 20);
                this.Replace("b.db");
                FluentActions.Invoking(() => this.Open(second)).Should().Throw<IOException>().WithMessage(Refused);
            }
            // Direct checkpoints its own log when it closes; the last Shared connection leaves the log behind.
            if (first != Direct) this.MoveLeftoverLog(() => { using var refused = this.Open(second); Count(refused, 1, 100); });
            using var db = this.Open(second);
            Count(db, 1, 100).Should().Be(100);
            Put(db, 9000, 30);
            Count(db, 9000, 30).Should().Be(30);
        }

        [Theory]
        [InlineData(Direct, Direct)]
        [InlineData(OneFile, OneFile)]
        [InlineData(OneFile, Direct)]
        public void A_missing_file_is_not_created_beside_the_old_owner(string first, string second)
        {
            if (Windows && first == Direct) return;
            if (BothLegacy(first, second)) return;
            using (var old = this.Open(first))
            {
                Put(old, 5000, 20);
                File.Delete(this.Database);
                FluentActions.Invoking(() => this.Open(second)).Should().Throw<IOException>().WithMessage(Refused);
                File.Exists(this.Database).Should().BeFalse();
            }
            if (first != Direct) this.MoveLeftoverLog(() => { using var refused = this.Open(second); Count(refused, 1, 100); });
            using var db = this.Open(second);
            Put(db, 9000, 30);
            Count(db, 9000, 30).Should().Be(30);
        }

        // As in 5.0.21: every legacy Shared connection goes on with the file at the path, and keeps the others' writes.
        [Fact]
        public void Legacy_Shared_connections_follow_together()
        {
            this.MakeBackup("b.db");
            this.MakeBackup("c.db");
            using (var first = this.Open(Legacy))
            {
                Put(first, 5000, 20);
                this.Replace("b.db");
                this.MoveLeftoverLog(() => Put(first, 9000, 5));
                using (var second = this.Open(Legacy))
                {
                    for (var i = 0; i < 10; i++) { Put(second, 9000 + i * 10, 5); Put(first, 9005 + i * 10, 5); }
                    // At 50 pages, which these writes come close to, the end of an operation checkpoints and removes the log.
                    first.Checkpoint();
                    Put(first, 9095, 5);
                    this.Replace("c.db");
                    this.MoveLeftoverLog(() => Put(first, 9000, 5));
                    for (var i = 0; i < 10; i++) { Put(first, 9000 + i * 10, 5); Put(second, 9005 + i * 10, 5); }
                }
                Count(first, 9000, 100).Should().Be(100);
                first.Rebuild();
            }
            using var again = this.Open(Direct);
            Count(again, 9000, 100).Should().Be(100);
            Count(again, 1, 100).Should().Be(100);
        }

        // Another process opened the new file: the connection does not follow into it, also not to clean up its log.
        [Fact]
        public void Legacy_Shared_leaves_a_file_alone_that_another_process_owns()
        {
            this.MakeBackup("b.db");
            var log = Path.Combine(_directory, "x-log.db");
            using (var old = this.Open(Legacy))
            {
                Put(old, 5000, 20);
                this.Replace("b.db");
                using var other = new DatabaseFileLock(this.Database, false, false, admission: true);
                other.Admit(shared: false);
                // Windows: the old connection keeps a handle on its log between operations.
                using (var stream = new FileStream(log, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) stream.SetLength(0);
                FluentActions.Invoking(() => Put(old, 9000, 30)).Should().Throw<IOException>()
                    .WithMessage("Database admission refused: another process*");
                old.Dispose();
                File.Exists(log).Should().BeTrue("the log at the path is the other process's");
            }
            using var db = this.Open(Direct);
            Count(db, 1, 10000).Should().Be(100);
        }

        // A participant that only lingers after the last Dispose is no user of the old file.
        [Fact]
        public void A_lingering_participant_does_not_refuse_the_new_file()
        {
            using (var db = this.Open(OneFile + ";Shared Linger=600000")) Put(db, 5000, 20);
            this.MakeBackup("b.db");
            this.Replace("b.db");
            using (var db = this.Open(OneFile + ";Shared Linger=600000")) { Count(db, 1, 100).Should().Be(100); Put(db, 9000, 30); }
            File.Delete(this.Database);
            using (var db = this.Open(OneFile + ";Shared Linger=600000")) { Count(db, 1, 10000).Should().Be(0); Put(db, 9000, 30); }
            using (var db = this.Open(Direct)) Count(db, 9000, 30).Should().Be(30);
        }

        [Theory]
        [InlineData(Direct)]
        [InlineData(OneFile)]
        [InlineData(Legacy)]
        public void A_rename_while_closed_and_a_rebuild_are_no_replacement(string options)
        {
            using (var db = this.Open(options)) { Put(db, 1, 100); db.Rebuild(); Put(db, 200, 10); db.Rebuild(); }
            LiteDatabase.ReleaseIdle(this.Database);
            File.Move(this.Database, this.Database + ".moved");
            using (var db = this.Open(options)) Put(db, 5000, 5);
            LiteDatabase.ReleaseIdle(this.Database);
            File.Delete(this.Database);
            File.Move(this.Database + ".moved", this.Database);
            using (var db = this.Open(options))
            {
                Count(db, 1, 1000).Should().Be(110);
                using var peer = this.Open(options);
                peer.GetCollection("docs").Count().Should().Be(110);
            }
        }
    }
}
#endif
