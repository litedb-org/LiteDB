#if NET8_0_OR_GREATER && (DEBUG || TESTING)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Review finding 5 of #3146 (2 of #3132): the files beside a database have the rights of the data file,
    /// not those of the account that happened to come first. With two accounts, each with umask 022, the
    /// second one could neither attach (-shm) nor read what the first had written (-log).
    /// These cases look at the rights, because a test has one account only.
    /// </summary>
    public class DatabaseFileRights_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-rights-" + Guid.NewGuid().ToString("N"));
        private readonly string[] _before;
        private string Filename => Path.Combine(_directory, "test.db");
        private string Log => Path.Combine(_directory, "test-log.db");

        public DatabaseFileRights_Tests()
        {
            Directory.CreateDirectory(_directory);
            using (var db = new LiteDatabase(Filename)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 0 });
            _before = Directory.GetFiles(_directory, "*", SearchOption.AllDirectories);
        }

        public void Dispose() => Directory.Delete(_directory, true);

        private static UnixFileMode Octal(string mode) => (UnixFileMode)Convert.ToInt32(mode, 8);

        /// <summary>
        /// What LiteDB creates beside the data file while a database is open and has a log. Not what was there before: macOS
        /// has a lock file for the data file from its first open.
        /// </summary>
        private string[] Sidecars() => Directory.GetFiles(_directory, "*", SearchOption.AllDirectories)
            .Where(x => !_before.Contains(x) && !Path.GetFileName(x).StartsWith("path-")).ToArray();

        [Theory]
        [InlineData("666", "shared")]
        [InlineData("660", "shared")]
        [InlineData("600", "shared")]
        [InlineData("640", "shared")]
        [InlineData("666", "direct")]
        [InlineData("600", "direct")]
        public void Files_beside_the_database_get_its_rights(string mode, string connection)
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal(mode));
            using var db = new LiteDatabase("Connection=" + connection + ";Filename=" + Filename);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var files = Sidecars();
            files.Should().Contain(Log);
            if (connection == "shared") files.Should().Contain(Filename + "-shm").And.Contain(Filename + "-lock");
            foreach (var file in files) File.GetUnixFileMode(file).Should().Be(Octal(mode), file);
        }

        // An interrupted rebuild blocks the database: whoever may use it must be able to read why, and to finish it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void The_marker_of_a_rebuild_gets_the_rights_of_the_database(bool oneFile)
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal("666"));
            var candidate = Path.Combine(_directory, "test-temp.db");
            File.Copy(Filename, candidate);
            RebuildRecovery.Begin(new EngineSettings { Filename = Filename, SharedOneFile = oneFile }, Path.Combine(_directory, "test-backup.db"),
                Path.Combine(_directory, "test-backup-log.db"), candidate);
            File.GetUnixFileMode(RebuildRecovery.GetMarkerFilename(Filename)).Should().Be(Octal("666"));
        }

        [Fact]
        public void An_account_that_may_not_write_a_foreign_database_is_told_apart()
        {
            if (OperatingSystem.IsWindows()) return;
            DatabaseFileRights.IsReaderOnly(Filename).Should().BeFalse();
            File.SetUnixFileMode(Filename, Octal("444"));
            DatabaseFileRights.IsReaderOnly(Filename).Should().BeFalse("it is its own");
            DatabaseFileRights.IsReaderOnly(Path.Combine(_directory, "missing.db")).Should().BeFalse();
            // everybody may read this file, and only root may write it
            DatabaseFileRights.IsReaderOnly("/etc/passwd").Should().Be(DatabaseUnixNative.Api.EffectiveUser() != 0);
        }

        /// <summary>An account that may only read must not be the one that creates the coordination file: its file would lock the writers out.</summary>
        [Fact]
        public void A_reader_that_comes_first_creates_no_coordination_file()
        {
            if (OperatingSystem.IsWindows()) return;
            DatabaseFileRights.ReaderOnly = true;
            try
            {
                using var db = new LiteDatabase("Connection=shared;ReadOnly=true;Filename=" + Filename);
                db.GetCollection("docs").Count().Should().Be(1);
                File.Exists(Filename + "-shm").Should().BeFalse();
            }
            finally { DatabaseFileRights.ReaderOnly = false; }
        }

        /// <summary>Two accounts open the database for the first time: the file of one is closed to the other until it has its rights.</summary>
        [Fact]
        public void A_new_file_of_another_account_gets_time_for_its_rights()
        {
            if (OperatingSystem.IsWindows() || DatabaseUnixNative.Api.EffectiveUser() == 0) return; // root may open everything
            var path = Filename + "-shm";
            File.WriteAllBytes(path, Array.Empty<byte>());
            File.SetUnixFileMode(path, UnixFileMode.None);
            using var started = new System.Threading.ManualResetEventSlim();
            var other = System.Threading.Tasks.Task.Run(() =>
            {
                started.Wait();
                System.Threading.Thread.Sleep(50);
                File.SetUnixFileMode(path, Octal("600"));
            });
            started.Set();
            DatabaseFileRights.Create(path, Filename);
            File.GetUnixFileMode(path).Should().Be(Octal("600"));
            other.Wait();

            // A file that stays closed, or an old one, does not hold anybody up for long.
            File.SetUnixFileMode(path, UnixFileMode.None);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            DatabaseFileRights.Create(path, Filename);
            clock.ElapsedMilliseconds.Should().BeLessThan(400);
            File.SetUnixFileMode(path, Octal("600"));
        }

        /// <summary>The files of two-file Shared: a killed process leaves them, and then every account has to use them.</summary>
        [Theory]
        [InlineData("660")]
        [InlineData("600")]
        public void Files_of_two_file_shared_mode_get_the_rights_of_the_database(string mode)
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal(mode));
            File.SetUnixFileMode(_directory, Octal("770"));
            SharedCoordinationFiles.Open(Filename, out var participation, out var page);
            using (participation)
            using (page)
            using (var registry = SharedReaderSlots.Create(Filename + "-readers"))
            {
                SharedCoordinationFallback.Revoke(Filename);
                var files = Directory.GetFiles(_directory, "test.db-shared-*").Concat(Directory.GetFiles(Filename + "-readers")).ToArray();
                files.Should().HaveCount(5);
                foreach (var file in files) File.GetUnixFileMode(file).Should().Be(Octal(mode), file);
                File.GetUnixFileMode(Filename + "-readers").Should().Be(Octal("770"));
            }
        }

        [Fact]
        public void The_sort_file_gets_the_rights_of_the_database()
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal("600"));
            using var factory = new EngineSettings { Filename = Filename }.CreateTempFactory();
            var modes = new List<UnixFileMode>();
            DatabaseFileRights.Created = path => modes.Add(File.GetUnixFileMode(path));
            try
            {
                using var stream = factory.GetStream(true, false);
                stream.Position = 20 * 1024 * 1024; // the first part of a sort stays in memory
                stream.Write(new byte[8192], 0, 8192);
            }
            finally { DatabaseFileRights.Created = null; }
            modes.Should().Equal(Octal("600"));
            Sidecars().Should().BeEmpty("a killed process must leave nothing");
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
        public void Files_beside_the_database_get_its_group()
        {
            if (OperatingSystem.IsWindows()) return;
            var own = Rights(Filename);
            var other = Groups().Where(x => x != own.Group).Take(1).ToArray();
            if (other.Length == 0) return; // this account is in one group only
            using (var data = DatabaseFileIdentity.Open(Filename, readOnly: false, create: false))
                DatabaseUnixNative.Api.ChangeOwner(data, uint.MaxValue, other[0]).Should().Be(0);
            File.SetUnixFileMode(Filename, Octal("660"));
            using var db = new LiteDatabase("Connection=shared;Filename=" + Filename);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            foreach (var file in Sidecars())
            {
                Rights(file).Should().Be((own.Owner, other[0]), file);
                File.GetUnixFileMode(file).Should().Be(Octal("660"), file);
            }
        }

        /// <summary>The first account in a group directory leaves the lock files to the group, not to its own first group.</summary>
        [Fact]
        public void The_admission_directory_gets_the_group_of_the_database_directory()
        {
            if (OperatingSystem.IsWindows()) return;
            var directory = Path.Combine(_directory, "group");
            Directory.CreateDirectory(directory);
            File.SetUnixFileMode(directory, Octal("770"));
            var own = Rights(directory);
            var other = Groups().Where(x => x != own.Group).Take(1).ToArray();
            if (other.Length == 0) return; // this account is in one group only
            using (var handle = DatabaseFileIdentity.OpenDirectory(directory))
                DatabaseUnixNative.Api.ChangeOwner(handle, uint.MaxValue, other[0]).Should().Be(0);
            using (new LiteDatabase(Path.Combine(directory, "new.db"))) { }
            var admission = Path.Combine(directory, ".litedb-admission");
            Rights(admission).Should().Be((own.Owner, other[0]));
            File.GetUnixFileMode(admission).Should().Be(Octal("770"));
            var locks = Directory.GetFiles(admission, "path-*");
            locks.Should().ContainSingle();
            Rights(locks[0]).Should().Be((own.Owner, other[0]));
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
        public void A_coordination_file_that_this_account_may_not_write_is_refused_with_what_to_do()
        {
            if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
            File.WriteAllBytes(Filename + "-shm", new byte[0]);
            File.SetUnixFileMode(Filename + "-shm", Octal("444"));
            Action open = () => new LiteDatabase("Connection=shared;Filename=" + Filename).Dispose();
            open.Should().Throw<Exception>().Which.ToString().Should().Contain("chmod ug=rwX,o= '" + DatabaseFileIdentity.CanonicalPath(Filename) + "'* '");
            File.SetUnixFileMode(Filename + "-shm", Octal("644"));
            open.Should().NotThrow();
        }

        /// <summary>Between the creation and the new rights nobody gets more than the data file grants.</summary>
        [Theory]
        [InlineData("600")]
        [InlineData("660")] // the file still belongs to the creator's group, not to that of the database
        public void A_new_file_never_grants_more_than_the_database(string mode)
        {
            if (OperatingSystem.IsWindows()) return;
            File.SetUnixFileMode(Filename, Octal(mode));
            var path = Path.Combine(_directory, "new");
            var seen = new List<UnixFileMode>();
            DatabaseFileRights.Created = created => seen.Add(File.GetUnixFileMode(created));
            try { DatabaseFileRights.Create(path, Filename); }
            finally { DatabaseFileRights.Created = null; }
            seen.Should().Equal(Octal("600"));
            File.GetUnixFileMode(path).Should().Be(Octal(mode));
        }

        /// <summary>Linux: named entries of the data file's access list count for the files beside it too.</summary>
        [Fact]
        public void An_access_list_of_the_database_is_copied()
        {
            if (!OperatingSystem.IsLinux()) return;
            // Version 2, then tag, permissions and id: owner rw, account 1002 rw, group r, mask rw, others nothing.
            var acl = new byte[] { 2, 0, 0, 0 }.Concat(Entry(0x01, 6)).Concat(Entry(0x02, 6, 1002)).Concat(Entry(0x04, 4))
                .Concat(Entry(0x10, 6)).Concat(Entry(0x20, 0)).ToArray();
            using (var data = DatabaseFileIdentity.Open(Filename, readOnly: false, create: false))
            {
                AdmissionDirectory.WriteAcl(data, acl);
                if (AdmissionDirectory.ReadAccessAcl(data) == null) return; // a volume without access lists
            }
            using var db = new LiteDatabase("Connection=shared;Filename=" + Filename);
            db.CheckpointSize = 0;
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            foreach (var path in new[] { Log, Filename + "-shm", Filename + "-lock" })
            {
                using var file = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
                AdmissionDirectory.ReadAccessAcl(file).Should().Equal(acl, path);
            }
        }

        /// <summary>The owner of the new file may be the account of a named entry, so the owner entry must let it write.</summary>
        [Fact]
        public void The_creator_can_write_a_file_with_a_copied_access_list()
        {
            if (!OperatingSystem.IsLinux()) return;
            byte[] Acl(ushort owner) => new byte[] { 2, 0, 0, 0 }.Concat(Entry(0x01, owner)).Concat(Entry(0x02, 6, 1002))
                .Concat(Entry(0x04, 4)).Concat(Entry(0x10, 6)).Concat(Entry(0x20, 0)).ToArray();
            using (var data = DatabaseFileIdentity.Open(Filename, readOnly: false, create: false))
            {
                if (!AdmissionDirectory.WriteAcl(data, Acl(4))) return; // a volume without access lists
            }
            CreateAndSeeWhatOthersGet(Log).Should().Be(Octal("600"));
            using var log = DatabaseFileIdentity.Open(Log, readOnly: true, create: false);
            AdmissionDirectory.ReadAccessAcl(log).Should().Equal(Acl(6));
        }

        /// <summary>A directory's default access list may name accounts that have no rights to the data file.</summary>
        [Fact]
        public void Accounts_named_by_the_directory_get_no_rights()
        {
            if (!OperatingSystem.IsLinux()) return;
            // Owner rwx, account 1002 rwx, group rwx, mask rwx, others nothing: a new file inherits these entries.
            var acl = new byte[] { 2, 0, 0, 0 }.Concat(Entry(0x01, 7)).Concat(Entry(0x02, 7, 1002)).Concat(Entry(0x04, 7))
                .Concat(Entry(0x10, 7)).Concat(Entry(0x20, 0)).ToArray();
            if (SetAttribute(_directory, "system.posix_acl_default", acl, (UIntPtr)acl.Length, 0) != 0) return; // no access lists here
            var inherited = Path.Combine(_directory, "inherited");
            File.WriteAllText(inherited, "");
            using (var file = DatabaseFileIdentity.Open(inherited, readOnly: true, create: false)) AdmissionDirectory.ReadAccessAcl(file).Should().NotBeNull();

            File.SetUnixFileMode(Filename, Octal("640"));
            CreateAndSeeWhatOthersGet(Log).Should().Be(Octal("600"));
            using (var log = DatabaseFileIdentity.Open(Log, readOnly: true, create: false)) AdmissionDirectory.ReadAccessAcl(log).Should().BeNull();
            File.GetUnixFileMode(Log).Should().Be(Octal("640"));
        }

        /// <summary>The mode of the new file before it has its final rights; with an access list its group bits are the mask.</summary>
        private UnixFileMode CreateAndSeeWhatOthersGet(string path)
        {
            var seen = new List<UnixFileMode>();
            DatabaseFileRights.Created = created => seen.Add(File.GetUnixFileMode(created));
            try { DatabaseFileRights.Create(path, Filename); }
            finally { DatabaseFileRights.Created = null; }
            return seen.Should().ContainSingle().Subject;
        }

        [DllImport("libc", EntryPoint = "setxattr", SetLastError = true)]
        private static extern int SetAttribute(string path, string name, byte[] value, UIntPtr size, int flags);

        private static byte[] Entry(ushort tag, ushort permissions, uint id = uint.MaxValue) =>
            BitConverter.GetBytes(tag).Concat(BitConverter.GetBytes(permissions)).Concat(BitConverter.GetBytes(id)).ToArray();

        private static (uint Owner, uint Group) Rights(string path)
        {
            using var file = Directory.Exists(path) ? DatabaseFileIdentity.OpenDirectory(path) : DatabaseFileIdentity.Open(path, readOnly: true, create: false);
            var stat = new byte[256];
            DatabaseUnixNative.Stat(file, stat).Should().Be(0);
            return (DatabaseUnixNative.StatOwner(stat), DatabaseUnixNative.StatGroup(stat));
        }

        private static uint[] Groups()
        {
            var start = new System.Diagnostics.ProcessStartInfo("id", "-G") { RedirectStandardOutput = true };
            using var process = System.Diagnostics.Process.Start(start);
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(uint.Parse).ToArray();
        }
    }
}
#endif
