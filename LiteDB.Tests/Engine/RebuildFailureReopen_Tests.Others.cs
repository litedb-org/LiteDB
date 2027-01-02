using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Direct;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    // Other threads, other programs and other kinds of databases.
    public partial class RebuildFailureReopen_Tests
    {
        [Fact]
        public void Calls_of_other_threads_recover_with_the_database()
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                var obstacle = Directory.CreateDirectory(FileHelper.GetLogFile(Temp));
                var stop = false;
                var inserted = 0;
                var calls = Task.Factory.StartNew(() =>
                {
                    var unexpected = new List<Exception>();
                    for (var id = 100; !Volatile.Read(ref stop); id++)
                    {
                        try { db.GetCollection("other").Insert(Row(id)); inserted++; }
                        catch (LiteException ex) when (ex.ErrorCode == LiteException.ENGINE_DISPOSED) { }
                        catch (Exception ex) { unexpected.Add(ex); }
                    }
                    return unexpected;
                }, TaskCreationOptions.LongRunning);
                for (var i = 0; i < 20; i++)
                {
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<Exception>().Which.Data.Contains(RebuildService.ReopenErrorDataKey).Should().BeFalse();
                }
                Volatile.Write(ref stop, true);
                calls.Wait(TimeSpan.FromSeconds(60)).Should().BeTrue();
                calls.Result.Should().BeEmpty();
                obstacle.Delete();
                inserted.Should().BeGreaterThan(0);
                AssertRows(db, 2);
                db.GetCollection("other").Count().Should().Be(inserted, "each confirmed insert is there once, each refused one is not");
            }
            AssertCold(null, 2);
        }

        public enum Damage { Moved, Deleted, Replaced, Truncated }

        public static IEnumerable<object[]> Damages() =>
            from damage in (Damage[])Enum.GetValues(typeof(Damage))
            from during in new[] { false, true }
            select new object[] { damage, during };

        /// <summary>The caller retries with the same options: the read errors of the first attempt are not reported again.</summary>
        [Theory]
        [InlineData(Direct)]
        [InlineData(Shared)]
        public void A_retry_with_the_same_options_reports_each_read_error_once(string mode)
        {
            using (var db = Open(null, Direct))
            {
                db.GetCollection("rows").Insert(Enumerable.Range(1, 50).Select(x => new BsonDocument { ["_id"] = x, ["payload"] = new byte[1000] }));
            }
            var bytes = File.ReadAllBytes(Filename);
            var page = Enumerable.Range(1, bytes.Length / 8192 - 1).Select(x => x * 8192).First(x => bytes[x + 4] == 4); // a data page
            for (var i = 100; i < 3000; i++) bytes[page + i] ^= 0x5a;
            File.WriteAllBytes(Filename, bytes);
            var copy = Path.Combine(_directory, "copy.db");
            File.Copy(Filename, copy);
            int once;
            using (var db = new LiteDatabase(copy))
            {
                db.Rebuild(new RebuildOptions());
                once = db.GetCollection("_rebuild_errors").Count();
            }
            once.Should().BeGreaterThan(0);
            using (var db = Open(null, mode))
            {
                var options = new RebuildOptions();
                Fail("after-temp-install");
                Action rebuild = () => db.Rebuild(options);
                rebuild.Should().Throw<IOException>();
                RebuildService.SimulateInstallFailure = null;
                db.Rebuild(options);
                db.GetCollection("_rebuild_errors").Count().Should().Be(once);
            }
        }

        /// <summary>
        /// The rebuild must neither create an empty database at the path nor go on in the file of somebody else:
        /// this process holds no lock on either, so a second process could write there as well.
        /// </summary>
        [UnixTheory] // Windows keeps a file that Direct has open.
        [MemberData(nameof(Damages))]
        public void A_file_that_is_no_longer_the_admitted_one_is_not_opened(Damage damage, bool during)
        {
            var foreign = Path.Combine(_directory, "foreign.db");
            using (var other = new LiteDatabase(foreign)) other.GetCollection("foreign").Insert(Row(1));
            var foreignBytes = File.ReadAllBytes(foreign);
            var moved = Path.Combine(_directory, "moved.db");

            void Strike()
            {
                if (damage == Damage.Truncated)
                {
                    File.Copy(Filename, moved);
                    using var file = new FileStream(Filename, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    file.SetLength(0);
                    return;
                }
                File.Move(Filename, moved);
                if (damage == Damage.Deleted) File.Delete(moved);
                if (damage == Damage.Replaced) File.Move(foreign, Filename);
            }

            using (var db = Open(null, Direct))
            {
                Seed(db, wal: false);
                if (!during) Strike();
                else RebuildService.SimulateInstallFailure = phase =>
                {
                    if (phase != "before-recovery-marker") return;
                    Strike();
                    throw new IOException("injected " + phase);
                };

                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<Exception>();
                RebuildService.SimulateInstallFailure = null;

                if (during || damage == Damage.Truncated)
                {
                    Action read = () => db.GetCollection("rows").Count();
                    read.Should().Throw<LiteException>();
                    Action write = () => db.GetCollection("rows").Insert(Row(3));
                    write.Should().Throw<LiteException>();
                }
                else
                {
                    // Refused before the close: the connection still has its own file.
                    rebuild.Should().Throw<IOException>().WithMessage("*was replaced, moved or deleted while a Direct connection*");
                    AssertRows(db, 2);
                }
                File.Exists(Filename).Should().Be(damage == Damage.Replaced || damage == Damage.Truncated);
            }
            if (damage == Damage.Replaced) File.ReadAllBytes(Filename).Should().Equal(foreignBytes);
            if (damage == Damage.Truncated) new FileInfo(Filename).Length.Should().Be(0);
            File.Exists(Marker).Should().BeFalse();
        }

        [Theory]
        [InlineData("after-temp-install", null)]
        [InlineData("after-temp-install", "before-source-rollback")]
        public void The_opened_database_is_the_one_this_process_has_locked(string failure, string rollbackFailure)
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                Fail(failure, rollbackFailure);
                Action rebuild = () => db.Rebuild();
                rebuild.Should().Throw<IOException>();
                RebuildService.SimulateInstallFailure = null;
                AssertRows(db, 2);
                using var probe = new DatabaseFileLock(Filename, true, false, admission: true);
                probe.Conflicts(DatabaseFileLock.Admission).Should().BeTrue("another process must be refused");
            }
            using (var probe = new DatabaseFileLock(Filename, true, false, admission: true))
                probe.Conflicts(DatabaseFileLock.Admission).Should().BeFalse();
            AssertCold(null, 2);
        }

        [Fact]
        public void A_core_stopped_while_the_rebuild_waits_is_not_opened_again()
        {
            using (var db = Open(null, Direct))
            {
                Seed(db, wal: true);
                var host = DirectProcessHost.Attach(new EngineSettings { Filename = Filename });
                // After the check at the start of the call, before the rebuild has the files to itself.
                DirectProcessHost.BeforeMaintenance = _ =>
                {
                    DirectProcessHost.BeforeMaintenance = null;
                    host.Engine.StopHost(new IOException("device failure"));
                    host.Release((DirectFacadeLifetime)null);
                };
                try
                {
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<IOException>().WithMessage("*device failure*");
                }
                finally { DirectProcessHost.BeforeMaintenance = null; }
                Action use = () => db.GetCollection("rows").Count();
                use.Should().Throw<IOException>().WithMessage("*device failure*");
            }
            AssertCold(null, 2);
        }

        [Fact]
        public void A_dispose_inside_the_failing_rebuild_stays_final()
        {
            var db = Open(null, Direct);
            Seed(db, wal: true);
            RebuildService.SimulateInstallFailure = phase =>
            {
                if (phase != "after-temp-install") return;
                db.Dispose();
                throw new IOException("injected " + phase);
            };
            Action rebuild = () => db.Rebuild();
            var error = rebuild.Should().Throw<IOException>().WithMessage("injected after-temp-install").Which;
            RebuildService.SimulateInstallFailure = null;
            ReopenError(error).Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            Action use = () => db.GetCollection("rows").Count();
            use.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.ENGINE_DISPOSED);
            WindowsFileRelease.Retry(() => new FileStream(Filename, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
            AssertCold(null, 2);
        }

        [Theory]
        [InlineData(Direct)]
        [InlineData(Shared)]
        [OneFileData(SharedOneFile)]
        public void A_failure_right_after_a_transaction_handle_leaves_the_database_usable(string mode)
        {
            using (var db = Open(null, mode))
            {
                Seed(db, wal: true);
                var obstacle = Directory.CreateDirectory(FileHelper.GetLogFile(Temp));
                for (var id = 3; id < 6; id++)
                {
                    using (var transaction = db.BeginTransaction())
                    {
                        transaction.GetCollection("rows").Insert(Row(id));
                        transaction.Commit();
                    }
                    Action rebuild = () => db.Rebuild();
                    rebuild.Should().Throw<Exception>();
                    AssertRows(db, id);
                }
                obstacle.Delete();
                db.GetCollection("rows").Insert(Row(6));
            }
            AssertCold(null, 6);
        }

        [Theory]
        [InlineData(":memory:")]
        [InlineData(":temp:")]
        public void Rebuild_of_a_database_without_a_file_keeps_it(string filename)
        {
            using var db = new LiteDatabase(filename);
            db.GetCollection("rows").Insert(Row(1));
            db.Rebuild().Should().Be(0);
            db.GetCollection("rows").Insert(Row(2));
            db.GetCollection("rows").Count().Should().Be(2);
        }
    }
}
