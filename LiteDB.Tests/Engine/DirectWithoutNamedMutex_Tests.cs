using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Current .NET versions keep named mutexes on Unix below XDG_RUNTIME_DIR or the user's home, so an account
    /// with neither (a container with a numeric user or a read-only root file system) cannot create one. Direct
    /// mode must work there, as LiteDB 5.0.21 did. These tests simulate the failing runtime call, because older
    /// runtimes keep the mutexes in /tmp; .github/scripts/direct-container-accounts.sh runs the real containers.
    /// </summary>
    public class DirectWithoutNamedMutex_Tests : IDisposable
    {
        private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-no-mutex-" + Guid.NewGuid().ToString("N"));

        public DirectWithoutNamedMutex_Tests()
        {
            Directory.CreateDirectory(_directory);
            SharedMutexFactory.SimulateNoMutexStore.Value = true;
        }

        private string Filename => Path.Combine(_directory, "test.db");

        [Fact]
        public void Direct_creates_writes_checkpoints_and_rebuilds()
        {
            if (Windows) return;
            using (var db = new LiteDatabase(this.Filename))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
                db.Rebuild();
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
            }
            using (var db = new LiteDatabase(new ConnectionString { Filename = this.Filename, ReadOnly = true }))
                db.GetCollection("docs").Count().Should().Be(2);
        }

        [Fact]
        public void Shared_mode_says_what_it_needs_and_creates_no_database()
        {
            if (Windows) return;
            Action open = () => new LiteDatabase(new ConnectionString { Filename = this.Filename, Connection = ConnectionType.Shared }).Dispose();
            open.Should().Throw<IOException>().WithMessage("*XDG_RUNTIME_DIR*writable directory*Direct mode does not need*");
            File.Exists(this.Filename).Should().BeFalse();
        }

        /// <summary>The gate that orders this process's threads, without the lock file (which one owner enters again).</summary>
        [Fact]
        public void Threads_exclude_each_other_where_no_lock_file_is_taken()
        {
            if (Windows) return;
            File.WriteAllBytes(this.Filename, new byte[0]);
            using var inside = new ManualResetEventSlim();
            using var leave = new ManualResetEventSlim();
            var first = Task.Factory.StartNew(() =>
            {
                using var outer = NativeAdmission.EnterOpenPath(this.Filename, readOnly: false, create: true);
                using (NativeAdmission.EnterOpenPath(this.Filename, readOnly: false, create: true)) { }
                outer.FencesCreation.Should().BeFalse();
                inside.Set();
                leave.Wait(TimeSpan.FromSeconds(30));
            }, TaskCreationOptions.LongRunning);
            inside.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();

            Action second = () => NativeAdmission.EnterOpenPath(this.Filename, readOnly: false, create: true).Dispose();
            second.Should().Throw<IOException>("the first thread still owns the path").WithMessage("*admission is busy*");
            leave.Set();
            first.GetAwaiter().GetResult();
            second.Should().NotThrow();
        }

        public void Dispose()
        {
            SharedMutexFactory.SimulateNoMutexStore.Value = false;
            Directory.Delete(_directory, true);
        }
    }
}
