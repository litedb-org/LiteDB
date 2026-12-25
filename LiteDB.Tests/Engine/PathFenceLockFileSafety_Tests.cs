#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>Runs on Linux only: Darwin's identity admission lock still needs <c>.litedb-admission</c>.</summary>
    public sealed class LinuxFenceFallbackTheoryAttribute : TheoryAttribute
    {
        public LinuxFenceFallbackTheoryAttribute()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Skip = "Unix permission bits; Windows has no path lock file";
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                Skip = "Darwin's identity admission lock of a writable open needs .litedb-admission, so it is not created " +
                    "in a directory this process cannot write (docs/migration-v6.md); only the Linux path fence works without its lock file";
        }
    }

    /// <summary>
    /// How the path fence's lock file in <c>.litedb-admission</c> behaves on Unix beyond exclusion:
    /// permissions for every account of a shared directory, non-writable directories, symlinks and hard
    /// links at its name, and unqualified storage (D-23).
    /// </summary>
    public class PathFenceLockFileSafety_Tests : IDisposable
    {
        private const UnixFileMode Full = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        private const UnixFileMode ReadExecute = UnixFileMode.UserRead | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        private static readonly bool Unix = !RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        private readonly string _directory;

        public PathFenceLockFileSafety_Tests()
        {
            var directory = Path.Combine(Path.GetTempPath(), "litedb-pathfence-safety-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            // LiteDB names the physical path in its messages (Darwin: /var -> /private/var).
            _directory = Unix ? DatabaseFileIdentity.CanonicalPath(directory) : directory;
        }

        private string Filename => Path.Combine(_directory, "test.db");

        private string Admission => Path.Combine(_directory, ".litedb-admission");

        private string LockFilename => NativeAdmission.PathLockFilename(DatabaseFileIdentity.CanonicalPath(this.Filename));

        private LiteDatabase Open(ConnectionType connection) =>
            new LiteDatabase(new ConnectionString { Filename = this.Filename, Connection = connection });

        // Root may create files anywhere, so permission refusals cannot be observed.
        private bool CanBeDenied(string directory)
        {
            var mode = File.GetUnixFileMode(directory);
            File.SetUnixFileMode(directory, ReadExecute);
            try { using (File.Create(Path.Combine(directory, "probe"))) { } File.Delete(Path.Combine(directory, "probe")); return false; }
            catch (UnauthorizedAccessException) { return true; }
            finally { File.SetUnixFileMode(directory, mode); }
        }

        [Fact]
        public void Admission_directory_takes_the_database_directory_permission_bits()
        {
            if (!Unix) return;
            const UnixFileMode groupShared = Full | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;
            File.SetUnixFileMode(_directory, groupShared);

            using (NativeAdmission.EnterPath(this.Filename)) { }

            (File.GetUnixFileMode(this.Admission) & (UnixFileMode)0x1ff).Should().Be(groupShared,
                "another account of the group must be able to create lock files, whatever this process's umask");
            (File.GetUnixFileMode(this.LockFilename) & (UnixFileMode)0x1ff).Should().Be(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, "every account of the group reads the lock file");
        }

        [Fact]
        public void A_writer_names_the_admission_directory_when_only_it_is_not_writable()
        {
            if (!Unix || !this.CanBeDenied(_directory)) return;
            Directory.CreateDirectory(this.Admission);
            File.SetUnixFileMode(this.Admission, ReadExecute); // created by another account under umask 022
            try
            {
                Action create = () => { using var db = this.Open(ConnectionType.Direct); };

                var message = create.Should().Throw<IOException>().Which.Message;
                message.Should().Contain("The directory '" + this.Admission + "' is not writable")
                    .And.Contain("Pre-create '" + this.LockFilename + "'").And.Contain("every account that shares the database");
                File.Exists(this.Filename).Should().BeFalse();
            }
            finally { File.SetUnixFileMode(this.Admission, Full); }
        }

        [LinuxFenceFallbackTheory]
        [InlineData(ConnectionType.Direct)]
        [InlineData(ConnectionType.Shared)]
        public void Explicit_checkpoint_of_an_existing_wal_works_in_a_directory_this_process_cannot_write(ConnectionType connection)
        {
            if (!this.CanBeDenied(_directory)) return;
            using (var db = this.Open(connection)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            if (Directory.Exists(this.Admission)) Directory.Delete(this.Admission, true); // a database made before the lock file
            File.WriteAllBytes(Path.Combine(_directory, "test-log.db"), Array.Empty<byte>());
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            try
            {
                using var db = this.Open(connection);
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                db.Checkpoint();
                db.GetCollection("docs").Count().Should().Be(2);
                Directory.Exists(this.Admission).Should().BeFalse();
            }
            finally { File.SetUnixFileMode(_directory, Full); }
        }

        [Fact]
        public void A_symlink_at_the_lock_file_name_is_refused_without_creating_its_target()
        {
            if (!Unix) return;
            Directory.CreateDirectory(this.Admission);
            var target = Path.Combine(_directory, "created-through-the-link");
            File.CreateSymbolicLink(this.LockFilename, target);

            Action create = () => { using var db = this.Open(ConnectionType.Direct); };

            create.Should().Throw<IOException>().Which.Message.Should().Contain("must not be a symbolic link");
            File.Exists(target).Should().BeFalse("LiteDB never creates a symlink's target");
            File.Exists(this.Filename).Should().BeFalse();
        }

        [Fact]
        public void A_hard_linked_lock_file_is_refused()
        {
            if (!Unix) return;
            Directory.CreateDirectory(this.Admission);
            var original = Path.Combine(this.Admission, "elsewhere.lock");
            File.WriteAllBytes(original, Array.Empty<byte>());
            Link(original, this.LockFilename).Should().Be(0);

            Action create = () => { using var db = this.Open(ConnectionType.Direct); };

            create.Should().Throw<IOException>().Which.Message.Should().Contain("a file with a single link");
        }

        [Fact]
        public void A_fifo_at_the_lock_file_name_is_refused_without_waiting_for_a_writer()
        {
            if (!Unix) return;
            Directory.CreateDirectory(this.Admission);
            MakeFifo(this.LockFilename, 0x1b6).Should().Be(0);

            var create = Task.Run(() => { using var db = this.Open(ConnectionType.Direct); });
            var finished = ((IAsyncResult)create).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(30));
            if (!finished) using (new FileStream(this.LockFilename, FileMode.Open, FileAccess.Write)) { } // release the blocked open

            finished.Should().BeTrue("a FIFO's open must not wait for a writer while the path fence is held");
            create.Exception.Should().NotBeNull();
            create.Exception.InnerException.Should().BeOfType<IOException>()
                .Which.Message.Should().Contain("The lock file must be a regular file");
            File.Exists(this.Filename).Should().BeFalse();
        }

        [Fact]
        public void An_access_acl_of_the_database_directory_is_copied_instead_of_its_mask()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
            File.SetUnixFileMode(_directory, Full | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            // u::rwx g::r-x g:4242:rwx m::rwx o::--- and no default ACL: stat shows the mask rwx as the group bits.
            var directoryAcl = Acl((0x01, 7, None), (0x04, 5, None), (0x08, 7, 4242), (0x10, 7, None), (0x20, 0, None));
            if (SetAttribute(_directory, AccessAcl, directoryAcl, (UIntPtr)directoryAcl.Length, 0) != 0) return; // no POSIX ACLs here

            using (NativeAdmission.EnterPath(this.Filename)) { }

            ReadAttribute(this.Admission, AccessAcl).Should().Equal(directoryAcl,
                "the owning group must not gain write and the named group must keep its access");
            ReadAttribute(this.LockFilename, AccessAcl).Should().Equal(
                Acl((0x01, 6, None), (0x04, 4, None), (0x08, 4, 4242), (0x10, 4, None), (0x20, 0, None)),
                "the lock file grants the same accounts read access only");
        }

        [Fact]
        public void An_admission_directory_waiting_for_its_acl_copy_never_has_group_or_other_write()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
            File.SetUnixFileMode(_directory, Full | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            var directoryAcl = Acl((0x01, 7, None), (0x04, 5, None), (0x08, 7, 4242), (0x10, 7, None), (0x20, 5, None));
            if (SetAttribute(_directory, AccessAcl, directoryAcl, (UIntPtr)directoryAcl.Length, 0) != 0) return; // no POSIX ACLs here

            // The mode mkdir asks for is what a process that stops before the ACL copy leaves behind
            // (whatever the umask; under umask 002 the mask's group write would otherwise survive).
            var thread = Environment.CurrentManagedThreadId;
            var requested = -1;
            var original = DatabaseUnixNative.Api.MakeDirectory;
            DatabaseUnixNative.Api.MakeDirectory = (path, mode) =>
            {
                if (Environment.CurrentManagedThreadId == thread && path == this.Admission) requested = mode;
                return original(path, mode);
            };
            try { using (NativeAdmission.EnterPath(this.Filename)) { } }
            finally { DatabaseUnixNative.Api.MakeDirectory = original; }

            requested.Should().NotBe(-1, "the fence created .litedb-admission");
            (requested & 0x12).Should().Be(0, "the parent's group bits are its ACL mask, not the owning group's access");
            ReadAttribute(this.Admission, AccessAcl).Should().Equal(directoryAcl, "the ACL copy then grants what the parent grants");
        }

        [Fact]
        public void A_parent_acl_that_changes_while_it_is_read_leaves_the_admission_directory_without_group_write()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return;
            File.SetUnixFileMode(_directory, Full | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            // u::rwx g::r-x g:4242:rwx m::rwx o::r-x: stat shows group rwx, which is the mask.
            var directoryAcl = Acl((0x01, 7, None), (0x04, 5, None), (0x08, 7, 4242), (0x10, 7, None), (0x20, 5, None));
            if (SetAttribute(_directory, AccessAcl, directoryAcl, (UIntPtr)directoryAcl.Length, 0) != 0) return; // no POSIX ACLs here

            // The first read of the access ACL value sees a different size, as when the ACL changes in between.
            var thread = Environment.CurrentManagedThreadId;
            var torn = false;
            var original = DatabaseUnixNative.Api.GetAttribute;
            DatabaseUnixNative.Api.GetAttribute = (handle, name, value, size) =>
            {
                var result = original(handle, name, value, size);
                if (Environment.CurrentManagedThreadId != thread || value == null || name != AccessAcl || torn) return result;
                torn = true;
                return (IntPtr)((long)result - 8);
            };
            try { using (NativeAdmission.EnterPath(this.Filename)) { } }
            finally { DatabaseUnixNative.Api.GetAttribute = original; }

            torn.Should().BeTrue("the directory's ACL read was torn");
            (File.GetUnixFileMode(this.Admission) & (UnixFileMode)0x1ff).Should().Be(
                Full | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
                "without a copied ACL the parent's mask must not become the owning group's write access");
        }

        [Fact]
        public void A_lock_failure_on_unqualified_storage_keeps_the_mutex_alone_instead_of_refusing_the_open()
        {
            if (!Unix) return;
            File.WriteAllBytes(this.Admission, Array.Empty<byte>()); // e.g. a share that refuses the directory
            Action create = () => { using var db = this.Open(ConnectionType.Direct); };
            create.Should().Throw<IOException>("qualified storage refuses a fence it cannot take")
                .Which.Message.Should().Contain("must be a real directory");

            // D-23: such storage opens only with the opt-in, and then without the fence's lock file.
            using (AdmissionTestHooks.UnsupportedVolume(DatabaseFileIdentity.CanonicalPath(this.Filename)))
            using (var db = new LiteDatabase(new ConnectionString { Filename = this.Filename, Admission = AdmissionMode.UnsafeSharedStorage }))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                db.Checkpoint();
            }
            File.Exists(this.Filename).Should().BeTrue();
        }

        private const string AccessAcl = "system.posix_acl_access";
        private const uint None = uint.MaxValue; // ACL_UNDEFINED_ID

        private static byte[] Acl(params (ushort Tag, ushort Permissions, uint Id)[] entries)
        {
            var acl = new byte[4 + 8 * entries.Length];
            BitConverter.GetBytes(2u).CopyTo(acl, 0); // POSIX_ACL_XATTR_VERSION
            for (var i = 0; i < entries.Length; i++)
            {
                BitConverter.GetBytes(entries[i].Tag).CopyTo(acl, 4 + 8 * i);
                BitConverter.GetBytes(entries[i].Permissions).CopyTo(acl, 6 + 8 * i);
                BitConverter.GetBytes(entries[i].Id).CopyTo(acl, 8 + 8 * i);
            }
            return acl;
        }

        private static byte[] ReadAttribute(string path, string name)
        {
            var value = new byte[4096];
            var size = (long)GetAttribute(path, name, value, (UIntPtr)value.Length);
            return size < 0 ? Array.Empty<byte>() : value.AsSpan(0, (int)size).ToArray();
        }

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        private static extern int Link(string existing, string created);

        [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
        private static extern int MakeFifo(string path, int mode);

        [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
        private static extern int SetAttribute(string path, string name, byte[] value, UIntPtr size, int flags);

        [DllImport("libc", EntryPoint = "getxattr", SetLastError = true)]
        private static extern IntPtr GetAttribute(string path, string name, [Out] byte[] value, UIntPtr size);

        public void Dispose()
        {
            try
            {
                File.SetUnixFileMode(_directory, Full);
                if (Directory.Exists(this.Admission)) File.SetUnixFileMode(this.Admission, Full);
                Directory.Delete(_directory, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (PlatformNotSupportedException) { }
        }
    }
}
#endif
