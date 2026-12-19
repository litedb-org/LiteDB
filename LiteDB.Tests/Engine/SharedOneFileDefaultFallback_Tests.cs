#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// The default (one-file) connection keeps what dev opened: read-only queries without create
    /// rights (w1-08-01) and database names whose legacy control names exceed a path component
    /// (w1-08-02). Explicit-legacy controls stay in SharedReaderWrites_Tests and
    /// SharedCoordinatedLifecycle_Tests.
    /// </summary>
    public class SharedOneFileDefaultFallback_Tests
    {
        private const int Count = 200;

        // Unix Shared mode excludes other processes with a flock on <database>-lock (#3163). A read-only
        // open in a directory it cannot write cannot create that file. Reading without it is refused:
        // native admission does not fence a legacy-family writer of another mutex domain (the probe in
        // stack-refresh3's log), so the reader could read beside it. A pre-created lock file needs read
        // access only. Windows keeps its machine-wide mutex and creates no lock file.
        [MappedFact]
        public void Default_read_only_reads_a_data_only_copy_in_a_directory_without_create_rights()
        {
            WithDirectory(directory =>
            {
                var source = Path.Combine(directory, "source.db");
                Seed(source);
                var copies = Path.Combine(directory, "copy");
                Directory.CreateDirectory(copies);
                var filename = Path.Combine(copies, "test.db");
                var lockFile = filename + "-lock";
                File.Copy(source, filename);
                var bytes = File.ReadAllBytes(filename);
                // Darwin's admission lock file lives in the directory; its read-only fallback to the
                // data inode needs a data file without write bits (stable permissions fence writers).
                var restoreData = OperatingSystem.IsMacOS() ? DropWriteBits(filename) : null;
                using (var denied = DenyCreate(copies))
                {
                    if (!denied.Enforced) { restoreData?.Invoke(); return; } // root: the OS grants creation anyway
                    for (var repeat = 0; repeat < 2; repeat++)
                    {
                        Action open = () =>
                        {
                            using var db = new LiteDatabase($"Filename={filename};Connection=shared;ReadOnly=true");
                            ReadAll(db);
                        };
                        if (OperatingSystem.IsWindows()) open();
                        else open.Should().Throw<IOException>().Which.Message.Should()
                            .Contain("is not writable").And.Contain("Pre-create '" + lockFile + "'");
                        Directory.GetFileSystemEntries(copies).Should().Equal(filename);
                    }
                }
                File.ReadAllBytes(filename).Should().Equal(bytes);
                if (!OperatingSystem.IsWindows())
                {
                    // The operator pre-creates an empty lock file readable by every account.
                    using (File.Create(lockFile)) { }
                    File.SetUnixFileMode(lockFile, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                    using (DenyCreate(copies))
                    {
                        for (var repeat = 0; repeat < 2; repeat++)
                        {
                            using var db = new LiteDatabase($"Filename={filename};Connection=shared;ReadOnly=true");
                            ReadAll(db);
                            db.GetCollection("docs").FindOne(Query.EQ("key", 7))["_id"].AsInt32.Should().Be(7);
                        }
                        Directory.GetFileSystemEntries(copies).OrderBy(x => x, StringComparer.Ordinal)
                            .Should().Equal(new[] { filename, lockFile }.OrderBy(x => x, StringComparer.Ordinal));
                    }
                    new FileInfo(lockFile).Length.Should().Be(0);
                }
                restoreData?.Invoke();
                File.ReadAllBytes(filename).Should().Equal(bytes);
                // With create rights back, the same default connection selects one-file again.
                using (var db = new LiteDatabase($"Filename={filename};Connection=shared;ReadOnly=true")) ReadAll(db);
                if (SharedMemoryAuthority.IsPlatformQualified) File.Exists(filename + "-shm").Should().BeTrue();
            });
        }

        // Darwin only: without create rights the admission lock file cannot be made. The read-only
        // fallback to the data inode still refuses a writable data file (writers are not fenced)
        // and any existing ABI-2 authority (a participant may be live; its family claim is in the
        // lock file that cannot be read), and never creates or changes a file.
        [MappedTheory]
        [InlineData("writable-data")]
        [InlineData("authority-present")]
        public void Darwin_default_read_only_without_create_rights_refuses_unfenced_writers_and_an_existing_authority(string variant)
        {
            if (!OperatingSystem.IsMacOS()) return; // admission needs no directory entry elsewhere
            WithDirectory(directory =>
            {
                var source = Path.Combine(directory, "source.db");
                Seed(source);
                var copies = Path.Combine(directory, "copy");
                Directory.CreateDirectory(copies);
                var filename = Path.Combine(copies, "test.db");
                File.Copy(source, filename);
                var shm = SharedMemoryAuthority.PathFor(filename);
                if (variant == "authority-present") File.WriteAllBytes(shm, new byte[4096]);
                var restoreData = variant == "authority-present" ? DropWriteBits(filename) : null;
                var before = Directory.GetFileSystemEntries(copies).OrderBy(x => x, StringComparer.Ordinal).ToArray();
                var bytes = File.ReadAllBytes(filename);
                using (var denied = DenyCreate(copies))
                {
                    if (!denied.Enforced) { restoreData?.Invoke(); return; }
                    for (var repeat = 0; repeat < 2; repeat++)
                    {
                        Action open = () =>
                        {
                            using var db = new LiteDatabase($"Filename={filename};Connection=shared;ReadOnly=true");
                            ReadAll(db);
                        };
                        open.Should().Throw<Exception>().Which.Should().Match<Exception>(e => DatabaseLockFile.IsPermissionFailure(e));
                        Directory.GetFileSystemEntries(copies).OrderBy(x => x, StringComparer.Ordinal).Should().Equal(before);
                    }
                }
                restoreData?.Invoke();
                File.ReadAllBytes(filename).Should().Equal(bytes);
                if (variant == "authority-present") File.ReadAllBytes(shm).Should().Equal(new byte[4096]);
            });
        }

        [OneFileFact]
        public async Task Default_read_only_with_an_unusable_authority_still_refuses_a_live_one_file_participant()
        {
            await WithDirectoryAsync(async directory =>
            {
                var filename = Path.Combine(directory, "test.db");
                Seed(filename);
                var shm = filename + "-shm";
                using (var child = new MvccProcess("one-file-authority-hold", filename, null))
                {
                    await child.Expect("ready");
                    File.Exists(shm).Should().BeTrue();
                    using (var denied = DenyWrite(shm))
                    {
                        if (!denied.Enforced) return;
                        var bytes = File.ReadAllBytes(filename);
                        for (var repeat = 0; repeat < 2; repeat++)
                        {
                            Action open = () =>
                            {
                                using var db = new LiteDatabase($"Filename={filename};Connection=shared;ReadOnly=true");
                                ReadAll(db);
                            };
                            open.Should().Throw<IOException>().WithMessage("*Incompatible Shared coordination ABI family*");
                        }
                        File.ReadAllBytes(filename).Should().Equal(bytes);
                    }
                    child.Send("");
                    await child.Finish();
                }
                // No participant left: the same unwritable authority falls back, and a normal one reads.
                using (var denied = DenyWrite(shm))
                {
                    if (denied.Enforced)
                        using (var db = new LiteDatabase($"Filename={filename};Connection=shared;ReadOnly=true")) ReadAll(db);
                }
                using (var db = new LiteDatabase($"Filename={filename};Connection=shared;ReadOnly=true")) ReadAll(db);
            });
        }

        [MappedTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Default_protocol_opens_a_database_whose_legacy_control_names_exceed_a_component(bool readOnly)
        {
            WithDirectory(directory =>
            {
                // 243 bytes: the data, log, tmp and -shm names fit; "-shared-state" does not.
                var filename = Path.Combine(directory, new string('d', 240) + ".db");
                Seed(filename);
                for (var repeat = 0; repeat < 2; repeat++)
                {
                    using (var engine = new SharedEngine(new EngineSettings
                        { Filename = filename, ReadOnly = readOnly, SharedMutexNameStrategy = SharedMutexNameStrategy.Sha1Hash }))
                    using (var db = new LiteDatabase(engine))
                    {
                        ReadAll(db, readOnly ? 0 : repeat);
                        if (!readOnly)
                        {
                            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = Count + 1 + repeat, ["key"] = -1 });
                            ReadAll(db, repeat + 1);
                        }
                    }
                }
                if (SharedMemoryAuthority.IsPlatformQualified) File.Exists(filename + "-shm").Should().BeTrue();
                using (var cold = new LiteDatabase(filename)) ReadAll(cold, readOnly ? 0 : 2);
            });
        }

        private static void Seed(string filename)
        {
            using var db = new LiteDatabase(filename);
            db.GetCollection("docs").InsertBulk(Enumerable.Range(1, Count).Select(id => new BsonDocument
                { ["_id"] = id, ["key"] = id, ["payload"] = new string('p', 1000) }));
            db.GetCollection("docs").EnsureIndex("key");
        }

        private static void ReadAll(LiteDatabase db, int extra = 0)
        {
            var docs = db.GetCollection("docs").FindAll().ToList();
            docs.Count.Should().Be(Count + extra);
            docs.Where(d => d["key"].AsInt32 > 0).Select(d => d["_id"].AsInt32).Should().Equal(Enumerable.Range(1, Count));
            docs.Where(d => d["key"].AsInt32 > 0).Should().OnlyContain(d => d["payload"].AsString == new string('p', 1000));
        }

        private sealed class Denial : IDisposable
        {
            internal bool Enforced;
            internal Action Restore;
            public void Dispose() => Restore?.Invoke();
        }

        // Windows: deny CreateFiles/CreateDirectories; Unix: drop the directory's write bits.
        private static Denial DenyCreate(string directory)
        {
            var denial = new Denial { Restore = OperatingSystem.IsWindows() ? DenyCreateWindows(directory) : DropWriteBits(directory) };
            var probe = Path.Combine(directory, "probe-" + Guid.NewGuid().ToString("N"));
            try { using (File.Create(probe)) { } File.Delete(probe); }
            catch (UnauthorizedAccessException) { denial.Enforced = true; }
            return denial;
        }

        private static Denial DenyWrite(string file)
        {
            var denial = new Denial { Restore = OperatingSystem.IsWindows() ? SetReadOnlyAttribute(file) : DropWriteBits(file) };
            try { using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) { } }
            catch (UnauthorizedAccessException) { denial.Enforced = true; }
            return denial;
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static Action DenyCreateWindows(string directory)
        {
            var info = new DirectoryInfo(directory);
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User,
                FileSystemRights.CreateDirectories | FileSystemRights.CreateFiles,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return () =>
            {
                var current = info.GetAccessControl();
                current.RemoveAccessRule(rule);
                info.SetAccessControl(current);
            };
        }

        private static Action SetReadOnlyAttribute(string file)
        {
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
            return () => File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }

        [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
        private static Action DropWriteBits(string path)
        {
            var mode = File.GetUnixFileMode(path);
            File.SetUnixFileMode(path, mode & ~(UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite));
            return () => File.SetUnixFileMode(path, mode);
        }

        private static void WithDirectory(Action<string> test)
        {
            var directory = Path.Combine(SharedMappedDirectory.Root, "litedb-default-fallback-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try { test(directory); }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }

        private static async Task WithDirectoryAsync(Func<string, Task> test)
        {
            var directory = Path.Combine(SharedMappedDirectory.Root, "litedb-default-fallback-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try { await test(directory); }
            finally { WindowsFileRelease.DeleteDirectory(directory); }
        }
    }
}
#endif
