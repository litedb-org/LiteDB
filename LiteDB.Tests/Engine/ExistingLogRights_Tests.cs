#if NET8_0_OR_GREATER && (DEBUG || TESTING)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests.Regressions;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Unix: 5.x left the rights of the log to the umask, so beside a data file of mode 0600 it is readable for everybody.
    /// The first writable open takes away what goes beyond the data file. The logs with documents here come from 5.0.21.
    /// </summary>
    public class ExistingLogRights_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-log-rights-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string Log => Path.Combine(_directory, "test-log.db");

        public ExistingLogRights_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose() => Directory.Delete(_directory, true);

        private static UnixFileMode Octal(string mode) => (UnixFileMode)Convert.ToInt32(mode, 8);

        /// <summary>A data file and the log that 5.0.21 left when its process ended.</summary>
        private void Released(string password, string data, string log)
        {
            var name = password == null ? "plain" : "encrypted";
            File.WriteAllBytes(Filename, ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", name + ".db"));
            File.WriteAllBytes(Log, ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", name + "-log.db"));
            Modes(data, log);
        }

        private void Files(string data, string log)
        {
            File.WriteAllText(Filename, "data");
            File.WriteAllText(Log, "log");
            Modes(data, log);
        }

        private void Modes(string data, string log)
        {
            foreach (var path in new[] { Filename, Log }) RemoveList(path);
            File.SetUnixFileMode(Filename, Octal(data));
            File.SetUnixFileMode(Log, Octal(log));
        }

        [Theory]
        [InlineData("direct", null)]
        [InlineData("direct", "wal-secret")]
        [InlineData("shared", null)]
        [InlineData("shared", "wal-secret")]
        public void The_first_open_narrows_a_log_of_5x_and_keeps_its_documents(string connection, string password)
        {
            if (OperatingSystem.IsWindows()) return;
            Released(password, "600", "644");
            var seen = new List<UnixFileMode>();
            FileStreamFactory.AroundOpen = (path, access, share, stream) =>
            {
                // macOS: the temporary directory is behind a link, and the engine opens the real path.
                if (path.EndsWith(Log, StringComparison.Ordinal) && access != FileAccess.Read && File.Exists(Log)) lock (seen) seen.Add(File.GetUnixFileMode(Log));
            };
            try
            {
                using var db = new LiteDatabase(new ConnectionString
                {
                    Filename = Filename, Password = password, Connection = connection == "shared" ? ConnectionType.Shared : ConnectionType.Direct
                });
                db.GetCollectionNames().Should().NotBeEmpty();
                foreach (var name in db.GetCollectionNames().ToArray()) db.GetCollection(name).FindAll().ToList().Should().NotBeEmpty(name);
                db.CheckpointSize = 0;
                db.GetCollection("added").Insert(new BsonDocument { ["_id"] = 1 });
                File.GetUnixFileMode(Log).Should().Be(Octal("600"));
            }
            finally { FileStreamFactory.AroundOpen = null; }
            seen.Should().NotBeEmpty().And.OnlyContain(x => x == Octal("600"), "the log is narrowed before the engine writes to it");
        }

        [Theory]
        [InlineData("direct", null)]
        [InlineData("direct", "wal-secret")]
        [InlineData("shared", null)]
        [InlineData("shared", "wal-secret")]
        public void A_read_only_open_changes_no_rights(string connection, string password)
        {
            if (OperatingSystem.IsWindows()) return;
            Released(password, "600", "644");
            var log = File.ReadAllBytes(Log);
            using (var db = new LiteDatabase(new ConnectionString
            {
                Filename = Filename, Password = password, ReadOnly = true, LegacyIndexScan = true,
                Connection = connection == "shared" ? ConnectionType.Shared : ConnectionType.Direct
            })) db.GetCollectionNames().Should().NotBeEmpty();
            File.GetUnixFileMode(Log).Should().Be(Octal("644"));
            File.ReadAllBytes(Log).Should().Equal(log);
        }

        [Fact]
        public void An_open_that_fails_changes_no_rights()
        {
            if (OperatingSystem.IsWindows()) return;
            Released("wal-secret", "600", "644");
            Action open = () => new LiteDatabase(new ConnectionString { Filename = Filename, Password = "wrong" }).Dispose();
            open.Should().Throw<LiteException>();
            File.GetUnixFileMode(Log).Should().Be(Octal("644"));
        }

        /// <summary>5.x also leaves an empty log. It is used again, so it counts too.</summary>
        [Fact]
        public void An_empty_log_is_narrowed()
        {
            if (OperatingSystem.IsWindows()) return;
            using (var db = new LiteDatabase(Filename)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            File.WriteAllBytes(Log, new byte[0]);
            Modes("600", "644");
            using (var db = new LiteDatabase(Filename))
            {
                db.CheckpointSize = 0;
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2 });
                File.GetUnixFileMode(Log).Should().Be(Octal("600"));
            }
        }

        /// <summary>Only what goes beyond the data file is removed; the log never gets a right that it did not have.</summary>
        [Theory]
        [InlineData("600", "644", "600")]
        [InlineData("600", "666", "600")]
        [InlineData("640", "644", "640")]
        [InlineData("660", "644", "640")]
        [InlineData("644", "664", "644")]
        [InlineData("666", "644", "644")]
        [InlineData("666", "600", "600")]
        [InlineData("604", "640", "600")]
        [InlineData("400", "644", "600")]
        public void Rights_beyond_the_data_file_are_removed(string data, string log, string expected)
        {
            if (OperatingSystem.IsWindows()) return;
            Files(data, log);
            for (var i = 0; i < 2; i++)
            {
                DatabaseFileRights.Narrow(Log, Filename);
                File.GetUnixFileMode(Log).Should().Be(Octal(expected));
            }
            File.GetUnixFileMode(Filename).Should().Be(Octal(data));
            File.ReadAllText(Log).Should().Be("log");
        }

        [Fact]
        public void Links_and_missing_files_are_left_alone()
        {
            if (OperatingSystem.IsWindows()) return;
            Files("600", "644");
            var other = Path.Combine(_directory, "other");
            File.Move(Log, other);
            DatabaseFileRights.Narrow(Log, Filename);
            File.Exists(Log).Should().BeFalse();

            File.CreateSymbolicLink(Log, other);
            DatabaseFileRights.Narrow(Log, Filename);
            File.GetUnixFileMode(other).Should().Be(Octal("644"));

            File.Delete(Log);
            HardLink(other, Log).Should().Be(0);
            DatabaseFileRights.Narrow(Log, Filename);
            File.GetUnixFileMode(other).Should().Be(Octal("644"), "the file has a second name");

            File.Delete(other);
            DatabaseFileRights.Narrow(Log, Filename);
            File.GetUnixFileMode(Log).Should().Be(Octal("600"), "now it is only the log");
        }

        /// <summary>The accounts of the group read the log as everybody could; they still can, and nobody else.</summary>
        [Theory]
        [InlineData("660", "644", "640")]
        [InlineData("660", "640", "600")]
        [InlineData("600", "644", "600")]
        public void A_log_of_another_group_goes_to_the_group_of_the_data_file(string data, string log, string expected)
        {
            if (OperatingSystem.IsWindows()) return;
            Files(data, log);
            var own = Rights(Log);
            var other = Groups().Where(x => x != own.Group).Take(1).ToArray();
            if (other.Length == 0 || !ChangeOwner(Filename, uint.MaxValue, other[0])) return; // this account is in one group only
            DatabaseFileRights.Narrow(Log, Filename);
            Rights(Log).Should().Be((own.Owner, other[0]));
            File.GetUnixFileMode(Log).Should().Be(Octal(expected));
        }

        /// <summary>The group of the data file is everybody to a log or new file of another group, so what it is denied nobody gets.</summary>
        [Theory]
        [InlineData("604", "600")]
        [InlineData("640", "600")]
        [InlineData("664", "644")]
        public void Without_the_group_of_the_data_file_nobody_gets_more_than_that_group(string data, string expected)
        {
            if (OperatingSystem.IsWindows()) return;
            Files(data, "644");
            var own = Rights(Log);
            var other = Groups().Where(x => x != own.Group).Take(1).ToArray();
            if (other.Length == 0 || !ChangeOwner(Filename, uint.MaxValue, other[0])) return; // this account is in one group only
            var native = DatabaseUnixNative.Api;
            var (change, set) = (native.ChangeOwner, native.SetAttribute);
            native.ChangeOwner = (handle, user, group) => -1; // as for an account that is not in that group
            native.SetAttribute = null; // and on a volume without access lists, which could name the group
            var created = Path.Combine(_directory, "new");
            try
            {
                DatabaseFileRights.Narrow(Log, Filename);
                DatabaseFileRights.Create(created, Filename);
            }
            finally { (native.ChangeOwner, native.SetAttribute) = (change, set); }
            foreach (var path in new[] { Log, created })
            {
                Rights(path).Should().Be(own, path);
                File.GetUnixFileMode(path).Should().Be(Octal(expected), path);
            }
        }

        /// <summary>To the data file, the group of such a log is everybody: what everybody may do is not too much.</summary>
        [Fact]
        public void A_log_of_another_group_without_too_many_rights_stays()
        {
            if (OperatingSystem.IsWindows()) return;
            Files("666", "664");
            var own = Rights(Log);
            var other = Groups().Where(x => x != own.Group).Take(1).ToArray();
            if (other.Length == 0 || !ChangeOwner(Filename, uint.MaxValue, other[0])) return; // this account is in one group only
            DatabaseFileRights.Narrow(Log, Filename);
            Rights(Log).Should().Be(own);
            File.GetUnixFileMode(Log).Should().Be(Octal("664"));
        }

        /// <summary>
        /// Root once opened the database of another account. Its log goes back to that account, which could read it before.
        /// A file that the account could not read stays with root: somebody may have moved it to this name.
        /// </summary>
        [Theory]
        [InlineData("644", 1002u)]
        [InlineData("640", 0u)]
        public void Root_returns_only_a_log_that_the_owner_could_read(string log, uint owner)
        {
            if (OperatingSystem.IsWindows() || DatabaseUnixNative.Api.EffectiveUser() != 0) return;
            Files("600", log);
            if (!ChangeOwner(Filename, 1002, 1002) || !ChangeOwner(Log, 0, 0)) return; // no such accounts in this container
            DatabaseFileRights.Narrow(Log, Filename);
            Rights(Log).Owner.Should().Be(owner);
            File.GetUnixFileMode(Log).Should().Be(Octal("600"));
        }

        [Fact]
        public void A_log_whose_rights_this_account_may_not_change_does_not_stop_the_open()
        {
            if (OperatingSystem.IsWindows()) return;
            Released(null, "600", "644");
            var native = DatabaseUnixNative.Api;
            var (mode, owner) = (native.ChangeMode, native.ChangeOwner);
            native.ChangeMode = (handle, bits) => -1;
            native.ChangeOwner = (handle, user, group) => -1;
            try
            {
                using var db = new LiteDatabase(Filename);
                db.GetCollectionNames().Should().NotBeEmpty();
            }
            finally { (native.ChangeMode, native.ChangeOwner) = (mode, owner); }
        }

        /// <summary>Accounts that only the log names lose it; those of the data file keep at most what the log gave them.</summary>
        [Fact]
        public void Access_lists_are_narrowed_too()
        {
            if (!OperatingSystem.IsLinux()) return;
            Files("640", "644");
            // The log names account 1003, the data file does not.
            if (!SetList(Log, List((0x01, 6, None), (0x02, 6, 1003), (0x04, 4, None), (0x10, 6, None), (0x20, 4, None)))) return; // no access lists here
            DatabaseFileRights.Narrow(Log, Filename);
            ReadList(Log).Should().BeNull();
            File.GetUnixFileMode(Log).Should().Be(Octal("640"));

            // The data file names account 1002 and its group may only read; the log has mode bits only.
            Files("600", "644");
            SetList(Filename, List((0x01, 6, None), (0x02, 6, 1002), (0x04, 0, None), (0x10, 6, None), (0x20, 0, None))).Should().BeTrue();
            DatabaseFileRights.Narrow(Log, Filename);
            ReadList(Log).Should().Equal(List((0x01, 6, None), (0x02, 4, 1002), (0x04, 0, None), (0x10, 6, None), (0x20, 0, None)));

            // A log with the list of the data file stays as it is.
            var list = ReadList(Filename);
            SetList(Log, list).Should().BeTrue();
            DatabaseFileRights.Narrow(Log, Filename);
            ReadList(Log).Should().Equal(list);
        }

        /// <summary>A list that cannot be read may name anybody, so nobody but the owner keeps the log.</summary>
        [Fact]
        public void A_list_that_cannot_be_read_leaves_the_log_to_its_owner()
        {
            if (!OperatingSystem.IsLinux()) return;
            Files("660", "664");
            var native = DatabaseUnixNative.Api;
            var get = native.GetAttribute;
            if (get == null) return;
            native.GetAttribute = (handle, name, value, size) => { SetError(5); return (IntPtr)(-1); };
            try { DatabaseFileRights.Narrow(Log, Filename); }
            finally { native.GetAttribute = get; }
            File.GetUnixFileMode(Log).Should().Be(Octal("600"));
        }

        private const uint None = uint.MaxValue;

        private static void SetError(int error) => System.Runtime.InteropServices.Marshal.SetLastPInvokeError(error);

        private static byte[] List(params (ushort Tag, ushort Permissions, uint Id)[] entries) => new byte[] { 2, 0, 0, 0 }
            .Concat(entries.SelectMany(x => BitConverter.GetBytes(x.Tag).Concat(BitConverter.GetBytes(x.Permissions)).Concat(BitConverter.GetBytes(x.Id)))).ToArray();

        private static bool SetList(string path, byte[] list)
        {
            using var file = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
            return AdmissionDirectory.WriteAcl(file, list) && (list.Length <= 28 || AdmissionDirectory.ReadAccessAcl(file) != null);
        }

        // The temp folder can have a default list that every new file inherits.
        private static void RemoveList(string path)
        {
            if (OperatingSystem.IsLinux() && ReadList(path) != null) SetList(path, List((0x01, 6, None), (0x04, 0, None), (0x20, 0, None)));
        }

        private static byte[] ReadList(string path)
        {
            using var file = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
            return AdmissionDirectory.ReadAccessAcl(file);
        }

        private static bool ChangeOwner(string path, uint owner, uint group)
        {
            using var file = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
            return DatabaseUnixNative.Api.ChangeOwner(file, owner, group) == 0;
        }

        private static (uint Owner, uint Group) Rights(string path)
        {
            using var file = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
            var stat = new byte[256];
            DatabaseUnixNative.Stat(file, stat).Should().Be(0);
            return (DatabaseUnixNative.StatOwner(stat), DatabaseUnixNative.StatGroup(stat));
        }

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
        private static extern int HardLink(string existing, string path);

        // Root may use any group, so one that it is not in serves as well.
        private static uint[] Groups()
        {
            if (DatabaseUnixNative.Api.EffectiveUser() == 0) return new[] { 0u, 1002u };
            var start = new System.Diagnostics.ProcessStartInfo("id", "-G") { RedirectStandardOutput = true };
            using var process = System.Diagnostics.Process.Start(start);
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(uint.Parse).ToArray();
        }
    }
}
#endif
