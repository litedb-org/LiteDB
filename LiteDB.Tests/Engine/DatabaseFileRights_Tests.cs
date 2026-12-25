#if NET8_0_OR_GREATER && (DEBUG || TESTING)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Unix: the files beside a database that hold its documents have the rights of the data file, not what the
    /// umask of the process leaves. The log of a 0600 database was readable for everybody.
    /// These cases look at the rights, because a test has one account only.
    /// </summary>
    public class DatabaseFileRights_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-rights-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string Log => Path.Combine(_directory, "test-log.db");
        private string Sort => Path.Combine(_directory, "test-tmp.db");

        public DatabaseFileRights_Tests()
        {
            Directory.CreateDirectory(_directory);
            using (var db = new LiteDatabase(Filename)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 0 });
        }

        public void Dispose() => Directory.Delete(_directory, true);

        private static UnixFileMode Octal(string mode) => (UnixFileMode)Convert.ToInt32(mode, 8);

        [Theory]
        [InlineData("666", "shared", null)]
        [InlineData("660", "shared", null)]
        [InlineData("600", "shared", null)]
        [InlineData("640", "shared", "secret")]
        [InlineData("666", "direct", null)]
        [InlineData("600", "direct", null)]
        [InlineData("600", "direct", "secret")]
        public void The_log_gets_the_rights_of_the_database(string mode, string connection, string password)
        {
            if (OperatingSystem.IsWindows()) return;
            var secret = password == null ? "" : ";Password=" + password;
            if (password != null)
            {
                File.Delete(Filename);
                using (new LiteDatabase("Filename=" + Filename + secret)) { }
            }
            File.SetUnixFileMode(Filename, Octal(mode));
            var open = "Connection=" + connection + ";Filename=" + Filename + secret;
            using (var db = new LiteDatabase(open))
            {
                db.CheckpointSize = 0;
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                File.GetUnixFileMode(Log).Should().Be(Octal(mode));
            }
            using (var db = new LiteDatabase(open)) db.GetCollection("docs").Count().Should().Be(2 - (password == null ? 0 : 1));
        }

        [Fact]
        public void The_sort_file_gets_the_rights_of_the_database()
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal("600"));
            using var factory = new EngineSettings { Filename = Filename }.CreateTempFactory();
            using (factory.GetStream(true, false)) File.GetUnixFileMode(Sort).Should().Be(Octal("600"));
        }

        /// <summary>The replacement is a full copy, so it and its log may not be readable for others while it is built either.</summary>
        [Theory]
        [InlineData("600")]
        [InlineData("666")]
        public void A_rebuilt_database_keeps_its_rights(string mode)
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal(mode));
            var created = new List<string>();
            using (var db = new LiteDatabase(Filename))
            {
                DatabaseFileRights.Created = path =>
                {
                    new FileInfo(path).Length.Should().Be(0);
                    created.Add(Path.GetFileName(path));
                };
                try { db.Rebuild(); }
                finally { DatabaseFileRights.Created = null; }
                db.GetCollection("docs").Count().Should().Be(1);
            }
            created.Should().Contain("test-temp.db").And.Contain("test-temp-log.db");
            File.GetUnixFileMode(Filename).Should().Be(Octal(mode));
            File.GetUnixFileMode(Path.Combine(_directory, "test-backup.db")).Should().Be(Octal(mode));
        }

        /// <summary>An account may hand its file to every group it is in: the group of the database, not its own first one.</summary>
        [Fact]
        public void The_log_gets_the_group_of_the_database()
        {
            if (NativeFileRights.Api == null) return;
            var own = Rights(Filename);
            var other = Groups().Where(x => x != own.Group).Take(1).ToArray();
            if (other.Length == 0) return; // this account is in one group only
            ChangeOwner(Filename, uint.MaxValue, other[0]).Should().BeTrue();
            File.SetUnixFileMode(Filename, Octal("660"));
            DatabaseFileRights.Create(Log, Filename);
            Rights(Log).Should().Be((own.Owner, other[0]));
            File.GetUnixFileMode(Log).Should().Be(Octal("660"));
        }

        /// <summary>
        /// The new file can have another group than the database. The accounts of either group then count as everybody
        /// for one of the two files, so they get only what the database gives both its group and everybody.
        /// </summary>
        [Theory]
        [InlineData("604", "600")]
        [InlineData("640", "600")]
        [InlineData("664", "644")]
        [InlineData("666", "666")]
        public void A_log_of_another_group_gives_no_account_more_than_the_database(string mode, string expected)
        {
            if (NativeFileRights.Api == null) return;
            var own = Rights(Filename).Group;
            var other = Environment.IsPrivilegedProcess ? 2345 : Groups().Where(x => x != own).DefaultIfEmpty(own).First();
            if (other == own || !ChangeOwner(Filename, uint.MaxValue, other)) return; // this account is in one group only
            File.SetUnixFileMode(Filename, Octal(mode));
            var api = NativeFileRights.Api;
            var change = api.ChangeOwner;
            api.ChangeOwner = (file, owner, group) => -1; // as for an account that is not in the group of the database
            try { DatabaseFileRights.Create(Log, Filename); }
            finally { api.ChangeOwner = change; }
            Rights(Log).Group.Should().Be(own);
            File.GetUnixFileMode(Log).Should().Be(Octal(expected));
        }

        /// <summary>A tool that root runs on the database of a service must not leave a log that the service cannot use.</summary>
        [Fact]
        public void Root_leaves_the_log_to_the_owner_of_the_database()
        {
            if (NativeFileRights.Api == null || !Environment.IsPrivilegedProcess) return;
            if (!ChangeOwner(Filename, 1234, 2345)) return; // a container without the right to change owners
            File.SetUnixFileMode(Filename, Octal("600"));
            DatabaseFileRights.Create(Log, Filename);
            Rights(Log).Should().Be((1234u, 2345u));
            File.GetUnixFileMode(Log).Should().Be(Octal("600"));
        }

        /// <summary>A file that is there belongs to somebody: neither its rights nor the target of a link are touched.</summary>
        [Fact]
        public void Existing_files_and_links_stay_as_they_are()
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal("666"));
            var existing = Path.Combine(_directory, "existing");
            File.WriteAllText(existing, "x");
            File.SetUnixFileMode(existing, Octal("600"));
            DatabaseFileRights.Create(existing, Filename);
            File.GetUnixFileMode(existing).Should().Be(Octal("600"));
            File.ReadAllText(existing).Should().Be("x");

            var link = Path.Combine(_directory, "link");
            var target = Path.Combine(_directory, "target");
            File.CreateSymbolicLink(link, target);
            DatabaseFileRights.Create(link, Filename);
            File.Exists(target).Should().BeFalse("nothing is created through a link");
        }

        [Fact]
        public void Without_a_database_nothing_is_created()
        {
            if (OperatingSystem.IsWindows()) return;
            DatabaseFileRights.Create(Log, Path.Combine(_directory, "missing.db"));
            File.Exists(Log).Should().BeFalse();
        }

        /// <summary>Between the creation and the final rights only the owner has any.</summary>
        [Theory]
        [InlineData("600")]
        [InlineData("666")]
        public void A_new_file_never_grants_more_than_the_database(string mode)
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal(mode));
            var seen = new List<UnixFileMode>();
            DatabaseFileRights.Created = created => seen.Add(File.GetUnixFileMode(created));
            try { DatabaseFileRights.Create(Log, Filename); }
            finally { DatabaseFileRights.Created = null; }
            seen.Should().Equal(Octal("600"));
            File.GetUnixFileMode(Log).Should().Be(Octal(mode));
        }

        /// <summary>Linux: named entries of the data file's access list count for the log too.</summary>
        [Fact]
        public void An_access_list_of_the_database_is_copied()
        {
            if (!OperatingSystem.IsLinux() || NativeFileRights.Api == null) return;
            // Version 2, then tag, permissions and id: owner rw, account 1002 rw, group r, mask rw, others nothing.
            var acl = new byte[] { 2, 0, 0, 0 }.Concat(Entry(0x01, 6)).Concat(Entry(0x02, 6, 1002)).Concat(Entry(0x04, 4))
                .Concat(Entry(0x10, 6)).Concat(Entry(0x20, 0)).ToArray();
            using (var data = NativeFileRights.Api.OpenExisting(Filename))
            {
                if (!NativeFileRights.Api.WriteAccessList(data, acl)) return; // a volume without access lists
            }
            DatabaseFileRights.Create(Log, Filename);
            using (var log = NativeFileRights.Api.OpenExisting(Log)) NativeFileRights.Api.ReadAccessList(log).Should().Equal(acl);
        }

        /// <summary>The owner of the new file may be the account of a named entry, so the owner entry must let it write.</summary>
        [Fact]
        public void The_creator_can_write_a_file_with_a_copied_access_list()
        {
            if (!OperatingSystem.IsLinux() || NativeFileRights.Api == null) return;
            byte[] Acl(ushort owner) => new byte[] { 2, 0, 0, 0 }.Concat(Entry(0x01, owner)).Concat(Entry(0x02, 6, 1002))
                .Concat(Entry(0x04, 4)).Concat(Entry(0x10, 6)).Concat(Entry(0x20, 0)).ToArray();
            using (var data = NativeFileRights.Api.OpenExisting(Filename))
            {
                if (!NativeFileRights.Api.WriteAccessList(data, Acl(4))) return; // a volume without access lists
            }
            DatabaseFileRights.Create(Log, Filename);
            using (var log = NativeFileRights.Api.OpenExisting(Log)) NativeFileRights.Api.ReadAccessList(log).Should().Equal(Acl(6));
        }

        /// <summary>A directory's default access list may name accounts that have no rights to the data file.</summary>
        [Fact]
        public void Accounts_named_by_the_directory_get_no_rights()
        {
            if (!OperatingSystem.IsLinux() || NativeFileRights.Api == null) return;
            // Owner rwx, account 1002 rwx, group rwx, mask rwx, others nothing: a new file inherits these entries.
            var acl = new byte[] { 2, 0, 0, 0 }.Concat(Entry(0x01, 7)).Concat(Entry(0x02, 7, 1002)).Concat(Entry(0x04, 7))
                .Concat(Entry(0x10, 7)).Concat(Entry(0x20, 0)).ToArray();
            if (SetAttribute(_directory, "system.posix_acl_default", acl, (UIntPtr)acl.Length, 0) != 0) return; // no access lists here
            var inherited = Path.Combine(_directory, "inherited");
            File.WriteAllText(inherited, "");
            using (var file = NativeFileRights.Api.OpenExisting(inherited)) NativeFileRights.Api.ReadAccessList(file).Should().NotBeNull();

            // The data file can have a list of its own when the temp folder has a default one.
            RemoveAttribute(Filename, "system.posix_acl_access");
            using (var data = NativeFileRights.Api.OpenExisting(Filename)) NativeFileRights.Api.ReadAccessList(data).Should().BeNull();
            File.SetUnixFileMode(Filename, Octal("640"));
            DatabaseFileRights.Create(Log, Filename);
            using (var log = NativeFileRights.Api.OpenExisting(Log)) NativeFileRights.Api.ReadAccessList(log).Should().BeNull();
            File.GetUnixFileMode(Log).Should().Be(Octal("640"));
        }

        [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
        private static extern int SetAttribute(string path, string name, byte[] value, UIntPtr size, int flags);

        [DllImport("libc", EntryPoint = "removexattr", SetLastError = true)]
        private static extern int RemoveAttribute(string path, string name);

        private static byte[] Entry(ushort tag, ushort permissions, uint id = uint.MaxValue) =>
            BitConverter.GetBytes(tag).Concat(BitConverter.GetBytes(permissions)).Concat(BitConverter.GetBytes(id)).ToArray();

        private static bool ChangeOwner(string path, uint owner, uint group)
        {
            using var file = NativeFileRights.Api.OpenExisting(path);
            return NativeFileRights.Api.ChangeOwner(file, owner, group) == 0;
        }

        private static (uint Owner, uint Group) Rights(string path)
        {
            using var file = NativeFileRights.Api.OpenExisting(path);
            NativeFileRights.Api.TryStat(file, out var mode, out var owner, out var group).Should().BeTrue();
            (mode & 0x1ff).Should().Be((int)File.GetUnixFileMode(path));
            return (owner, group);
        }

        private static uint[] Groups()
        {
            using var process = Process.Start(new ProcessStartInfo("id", "-G") { RedirectStandardOutput = true });
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(uint.Parse).ToArray();
        }
    }
}
#endif
