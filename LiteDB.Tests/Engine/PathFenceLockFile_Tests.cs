#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The path fence (database creation, Direct maintenance, rebuild replacement) on Unix is the
    /// named mutex plus an exclusive flock on <c>.litedb-admission/path-*.lock</c>. A named mutex
    /// is process-local under Native AOT and per runtime store under the JIT, so only the flock
    /// excludes a process of another mutex domain. A second <see cref="SharedLockFile"/> on the
    /// same file stands in for such a process in-process (separate descriptors conflict), and
    /// flock(1) is a real second process that shares no named mutex with this one.
    /// </summary>
    public class PathFenceLockFile_Tests : IDisposable
    {
        private static readonly TimeSpan Blocked = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(10);
        private static readonly bool Windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-pathfence-" + Guid.NewGuid().ToString("N"));

        public PathFenceLockFile_Tests() => Directory.CreateDirectory(_directory);

        private string Filename => Path.Combine(_directory, "test.db");

        private string LockFilename => NativeAdmission.PathLockFilename(DatabaseFileIdentity.CanonicalPath(this.Filename));

        private LiteDatabase OpenDirect() =>
            new LiteDatabase(new ConnectionString { Filename = this.Filename, Connection = ConnectionType.Direct });

        [Fact]
        public void Path_fence_holds_its_lock_file_on_unix_until_release()
        {
            using (NativeAdmission.EnterPath(this.Filename))
            {
                if (Windows)
                {
                    Directory.Exists(Path.Combine(_directory, ".litedb-admission")).Should().BeFalse("Windows named mutexes are machine-wide");
                    return;
                }
                File.Exists(this.LockFilename).Should().BeTrue();
                var other = new SharedLockFile(this.LockFilename);
                other.Enter(TimeSpan.Zero).Should().BeFalse("the fence owner holds the flock");
            }
            var after = new SharedLockFile(this.LockFilename);
            after.Enter(TimeSpan.Zero).Should().BeTrue("disposal releases the flock");
            after.Exit();
        }

        [Fact]
        public void Nested_fence_on_one_thread_keeps_the_lock_file_until_the_outer_release()
        {
            if (Windows) return;
            using (NativeAdmission.EnterPath(this.Filename))
            {
                using (NativeAdmission.EnterPath(this.Filename)) { }
                new SharedLockFile(this.LockFilename).Enter(TimeSpan.Zero).Should().BeFalse("the outer fence still holds the flock");
            }
            var after = new SharedLockFile(this.LockFilename);
            after.Enter(TimeSpan.Zero).Should().BeTrue();
            after.Exit();
        }

        [Fact]
        public void Direct_rebuild_reenters_the_fence_inside_maintenance()
        {
            using (var db = this.OpenDirect())
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                db.Rebuild();
                db.GetCollection("docs").Count().Should().Be(1);
            }
            if (Windows) return;
            var after = new SharedLockFile(this.LockFilename);
            after.Enter(TimeSpan.Zero).Should().BeTrue("the fence is released after maintenance");
            after.Exit();
        }

        [Fact]
        public void Holder_in_another_mutex_domain_delays_direct_creation_until_it_releases()
        {
            if (Windows) return;
            Directory.CreateDirectory(Path.GetDirectoryName(this.LockFilename));
            var holder = new SharedLockFile(this.LockFilename);
            holder.Enter(TimeSpan.Zero).Should().BeTrue();
            Task create;
            try
            {
                create = Task.Run(() =>
                {
                    using var db = this.OpenDirect();
                    db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                });
                create.Wait(Blocked).Should().BeFalse("creation waits for the fence held by another mutex domain");
                File.Exists(this.Filename).Should().BeFalse();
            }
            finally { holder.Exit(); }
            create.Wait(Prompt).Should().BeTrue();
            create.GetAwaiter().GetResult();
            using var reopened = this.OpenDirect();
            reopened.GetCollection("docs").Count().Should().Be(1);
        }

        [Fact]
        public void Holder_that_keeps_the_lock_file_refuses_creation_as_busy_without_creating_the_database()
        {
            if (Windows) return;
            Directory.CreateDirectory(Path.GetDirectoryName(this.LockFilename));
            var holder = new SharedLockFile(this.LockFilename);
            holder.Enter(TimeSpan.Zero).Should().BeTrue();
            try
            {
                Action open = () => this.OpenDirect().Dispose();
                open.Should().Throw<IOException>().WithMessage("*admission is busy*");
                File.Exists(this.Filename).Should().BeFalse();
            }
            finally { holder.Exit(); }
        }

        private LiteDatabase OpenShared(bool readOnly = false) =>
            new LiteDatabase(new ConnectionString { Filename = this.Filename, Connection = ConnectionType.Shared, ReadOnly = readOnly });

        private string AdmissionDirectory => Path.GetDirectoryName(this.LockFilename);

        [Fact]
        public void Refused_and_read_only_shared_opens_of_an_existing_database_create_no_path_lock_file()
        {
            // macOS keeps native admission lock files in the same directory, so only Linux shows the fence alone.
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
            using (var created = this.OpenDirect()) created.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            // A database made before the lock file existed (5.0.21, or a copy without the directory).
            Directory.Delete(this.AdmissionDirectory, true);

            using (this.OpenDirect())
            {
                Action refused = () => this.OpenShared().Dispose();
                refused.Should().Throw<IOException>().WithMessage("*admission refused*");
            }
            Directory.Exists(this.AdmissionDirectory).Should().BeFalse("a refused open creates nothing");

            using (var reader = this.OpenShared(readOnly: true)) reader.GetCollection("docs").Count().Should().Be(1);
            Directory.Exists(this.AdmissionDirectory).Should().BeFalse("a read-only open creates nothing");
        }

        [Fact]
        public void Shared_open_of_an_existing_database_joins_a_held_path_lock_file()
        {
            if (Windows) return;
            using (var created = this.OpenDirect()) created.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var holder = new SharedLockFile(this.LockFilename);
            holder.Enter(TimeSpan.Zero).Should().BeTrue();
            try
            {
                Action open = () => this.OpenShared(readOnly: true).Dispose();
                open.Should().Throw<IOException>().WithMessage("*admission is busy*");
            }
            finally { holder.Exit(); }
            using var reader = this.OpenShared(readOnly: true);
            reader.GetCollection("docs").Count().Should().Be(1);
        }

        [Fact]
        public void Shared_open_that_creates_the_database_takes_the_path_lock_file()
        {
            if (Windows) return;
            Directory.CreateDirectory(this.AdmissionDirectory);
            var holder = new SharedLockFile(this.LockFilename);
            holder.Enter(TimeSpan.Zero).Should().BeTrue();
            try
            {
                Action open = () => this.OpenShared().Dispose();
                open.Should().Throw<IOException>().WithMessage("*admission is busy*");
                File.Exists(this.Filename).Should().BeFalse();
            }
            finally { holder.Exit(); }
        }

        [Fact]
        public void Shared_open_fence_takes_the_lock_file_only_where_it_exists_or_the_open_creates_the_database()
        {
            if (Windows) return;
            using (var created = this.OpenDirect()) created.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            Directory.Delete(this.AdmissionDirectory, true);
            using (var gate = NativeAdmission.EnterOpenPath(this.Filename, readOnly: false, create: true))
            {
                gate.FencesCreation.Should().BeFalse();
                Directory.Exists(this.AdmissionDirectory).Should().BeFalse();
            }
            File.Delete(this.Filename);
            using (var gate = NativeAdmission.EnterOpenPath(this.Filename, readOnly: false, create: true))
            {
                gate.FencesCreation.Should().BeTrue("an open that will create the database takes the lock file");
                File.Exists(this.LockFilename).Should().BeTrue();
            }
        }

        // In a directory this process cannot write it can create neither the database nor a replacement,
        // which the lock file orders, so readers and writers (an explicit checkpoint) keep the mutex alone.
        [Fact]
        public void Fence_keeps_the_mutex_alone_in_a_directory_this_process_cannot_write()
        {
            if (Windows) return;
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                try { using (File.Create(Path.Combine(_directory, "probe"))) { } return; } // root: creation is granted anyway
                catch (UnauthorizedAccessException) { }
                using (NativeAdmission.EnterPath(this.Filename, readOnly: true)) { }
                using (NativeAdmission.EnterPath(this.Filename)) { }
                Directory.Exists(Path.GetDirectoryName(this.LockFilename)).Should().BeFalse();
            }
            finally { File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        }

        [Fact]
        public void Another_process_and_the_path_fence_exclude_each_other()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || !File.Exists("/usr/bin/flock")) return;

            using (NativeAdmission.EnterPath(this.Filename))
            {
                RunFlock("-n", this.LockFilename, "true").Should().Be(1, "another process cannot lock the held fence");
            }
            RunFlock("-n", this.LockFilename, "true").Should().Be(0);

            // The other process holds the fence; this process waits for it.
            using var child = Process.Start(new ProcessStartInfo("/usr/bin/flock")
            {
                ArgumentList = { this.LockFilename, "sh", "-c", "echo held; sleep 1.5" },
                RedirectStandardOutput = true,
                UseShellExecute = false
            });
            child.StandardOutput.ReadLine().Should().Be("held");
            var waited = Stopwatch.StartNew();
            using (NativeAdmission.EnterPath(this.Filename))
            {
                waited.Elapsed.Should().BeGreaterThan(TimeSpan.FromMilliseconds(700));
            }
            child.WaitForExit(10000).Should().BeTrue();
        }

        private static int RunFlock(string option, string path, string command)
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/flock")
            {
                ArgumentList = { option, path, command },
                UseShellExecute = false
            });
            process.WaitForExit(10000).Should().BeTrue();
            return process.ExitCode;
        }

        public void Dispose()
        {
            try { Directory.Delete(_directory, true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
#endif
