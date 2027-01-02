#if NET8_0_OR_GREATER && (DEBUG || TESTING)
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Linux: a second account cannot give what it creates to the owner of the data file, nor to a group that it is not in.
    /// The access list of the new file names them, so the owner does not lose the database to whoever came first.
    /// One account runs these tests: root changes the data file, and the calls that a second account may not make fail.
    /// An ordinary account can only try a data file of another one of its groups.
    /// </summary>
    public class SecondAccountRights_Tests : IDisposable
    {
        private const uint Service = 1002, Team = 1003, Developer = 1004, Auditors = 1005, None = uint.MaxValue;
        private const ushort UserObject = 1, User = 2, GroupObject = 4, Group = 8, Mask = 16, Other = 32;

        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-second-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string Log => Path.Combine(_directory, "test-log.db");

        public SecondAccountRights_Tests()
        {
            Directory.CreateDirectory(_directory);
            using (var db = new LiteDatabase(Filename)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
        }

        public void Dispose() => Directory.Delete(_directory, true);

        /// <summary>False where this account may not change owners or the volume has no access lists.</summary>
        private bool Give(string path, uint owner, uint group, byte[] list)
        {
            if (!OperatingSystem.IsLinux() || CurrentUser() != 0 && owner != None) return false;
            using var file = Open(path);
            // A list of three entries only sets the mode, so a list with a name shows whether there are lists at all.
            if (!AdmissionDirectory.WriteAcl(file, List((UserObject, 6, None), (User, 6, 1), (GroupObject, 0, None), (Mask, 6, None), (Other, 0, None)))) return false;
            return DatabaseUnixNative.Api.ChangeOwner(file, owner, group) == 0 && AdmissionDirectory.WriteAcl(file, list);
        }

        private static void AsSecondAccount(Action action)
        {
            var native = DatabaseUnixNative.Api;
            var change = native.ChangeOwner;
            native.ChangeOwner = (handle, user, group) => -1;
            try { action(); }
            finally { native.ChangeOwner = change; }
        }

        private static byte[] Mode(int owner, int group, int others) =>
            List((UserObject, (ushort)owner, None), (GroupObject, (ushort)group, None), (Other, (ushort)others, None));

        [Fact]
        public void A_new_file_names_the_owner_and_the_group_of_the_database()
        {
            if (!Give(Filename, Service, Team, Mode(6, 6, 0))) return;
            AsSecondAccount(() => DatabaseFileRights.Create(Log, Filename));
            var expected = List((UserObject, 6, None), (User, 6, Service), (GroupObject, 0, None), (Group, 6, Team), (Mask, 6, None), (Other, 0, None));
            ReadList(Log).Should().Equal(expected);

            AsSecondAccount(() => DatabaseFileRights.Narrow(Log, Filename));
            ReadList(Log).Should().Equal(expected, "these names are not too much");
        }

        [Fact]
        public void A_new_file_that_cannot_get_the_group_names_it()
        {
            if (!OperatingSystem.IsLinux()) return;
            var own = GroupOf(Filename);
            var start = new System.Diagnostics.ProcessStartInfo("id", "-G") { RedirectStandardOutput = true };
            using var process = System.Diagnostics.Process.Start(start);
            var groups = process.StandardOutput.ReadToEnd().Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Select(uint.Parse).ToArray();
            process.WaitForExit();
            var other = CurrentUser() == 0 ? Team : groups.Where(x => x != own).DefaultIfEmpty(own).First();
            if (other == own || !Give(Filename, None, other, Mode(6, 6, 0))) return; // one group only, or no access lists
            AsSecondAccount(() => DatabaseFileRights.Create(Log, Filename));
            GroupOf(Log).Should().Be(own);
            ReadList(Log).Should().Equal(List((UserObject, 6, None), (GroupObject, 0, None), (Group, 6, other), (Mask, 6, None), (Other, 0, None)));
        }

        private static uint GroupOf(string path)
        {
            using var file = DatabaseFileIdentity.Open(path, readOnly: true, create: false);
            var stat = new byte[256];
            DatabaseUnixNative.Stat(file, stat).Should().Be(0);
            return DatabaseUnixNative.StatGroup(stat);
        }

        /// <summary>A group that the database shuts out stays out, although everybody else may read.</summary>
        [Fact]
        public void The_names_grant_no_more_than_the_database()
        {
            if (!Give(Filename, Service, Team, Mode(4, 0, 4))) return;
            AsSecondAccount(() => DatabaseFileRights.Create(Log, Filename));
            ReadList(Log).Should().Equal(List((UserObject, 6, None), (User, 4, Service), (GroupObject, 0, None), (Group, 0, Team), (Mask, 4, None), (Other, 4, None)));
        }

        /// <summary>The second account has access by a list. It owns the new file, so its own name goes and the others stay, without the mask's excess.</summary>
        [Fact]
        public void The_names_of_the_database_are_kept()
        {
            var second = CurrentUser();
            var list = List((UserObject, 6, None), (User, 6, second), (User, 6, Developer), (GroupObject, 6, None), (Group, 4, Auditors), (Mask, 4, None), (Other, 0, None));
            if (!Give(Filename, Service, Team, list)) return;
            AsSecondAccount(() => DatabaseFileRights.Create(Log, Filename));
            var expected = List((UserObject, 6, None), (User, 6, Service), (User, 4, Developer), (GroupObject, 0, None), (Group, 4, Team), (Group, 4, Auditors), (Mask, 6, None), (Other, 0, None));
            ReadList(Log).Should().Equal(expected);
            AsSecondAccount(() => DatabaseFileRights.Narrow(Log, Filename));
            ReadList(Log).Should().Equal(expected);
        }

        [Fact]
        public void A_rebuild_by_a_second_account_keeps_the_owner()
        {
            if (!Give(Filename, Service, Team, Mode(6, 6, 0))) return;
            AsSecondAccount(() =>
            {
                using var db = new LiteDatabase(Filename);
                db.Rebuild();
                db.GetCollection("docs").Count().Should().Be(1);
            });
            ReadList(Filename).Should().Equal(List((UserObject, 6, None), (User, 6, Service), (GroupObject, 0, None), (Group, 6, Team), (Mask, 6, None), (Other, 0, None)));
        }

        /// <summary>The lock files are for every account that may use the directory of the database, its owner included.</summary>
        [Fact]
        public void The_admission_directory_names_the_owner_of_the_database_directory()
        {
            var directory = Path.Combine(_directory, "shared");
            Directory.CreateDirectory(directory);
            if (!Give(directory, Service, Team, Mode(7, 7, 0))) return;
            var admission = Path.Combine(directory, ".litedb-admission");
            AsSecondAccount(() =>
            {
                AdmissionDirectory.Ensure(admission);
                AdmissionDirectory.CreateLockFile(Path.Combine(admission, "path-x.lock"));
            });
            ReadList(admission).Should().Equal(List((UserObject, 7, None), (User, 7, Service), (GroupObject, 0, None), (Group, 7, Team), (Mask, 7, None), (Other, 0, None)));
            // The directory belongs to the second account here, so its list says who else may read the lock file.
            ReadList(Path.Combine(admission, "path-x.lock")).Should().Equal(
                List((UserObject, 6, None), (User, 4, Service), (GroupObject, 0, None), (Group, 4, Team), (Mask, 4, None), (Other, 0, None)));
        }

        /// <summary>Names follow the data file: when it takes rights away, the next open takes them from the names too.</summary>
        [Fact]
        public void Names_lose_what_the_database_no_longer_grants()
        {
            if (!Give(Filename, Service, Team, Mode(6, 6, 0))) return;
            AsSecondAccount(() => DatabaseFileRights.Create(Log, Filename));
            Give(Filename, Service, Team, Mode(6, 4, 0)).Should().BeTrue();
            AsSecondAccount(() => DatabaseFileRights.Narrow(Log, Filename));
            ReadList(Log).Should().Equal(List((UserObject, 6, None), (User, 6, Service), (GroupObject, 0, None), (Group, 4, Team), (Mask, 6, None), (Other, 0, None)));
        }

        /// <summary>A log of 5.x names nobody. It is not known what the owner could do with it, so no name is added.</summary>
        [Fact]
        public void An_old_log_gets_no_names()
        {
            if (!Give(Filename, Service, Team, Mode(6, 6, 0))) return;
            File.WriteAllText(Log, "log");
            File.SetUnixFileMode(Log, (UnixFileMode)0x1a4); // 0644
            AsSecondAccount(() => DatabaseFileRights.Narrow(Log, Filename));
            ReadList(Log).Should().BeNull();
            File.GetUnixFileMode(Log).Should().Be((UnixFileMode)0x180);
        }

        /// <summary>With the owner's rights for everybody, mode bits are enough.</summary>
        [Fact]
        public void A_database_for_everybody_needs_no_names_for_its_owner()
        {
            if (!Give(Filename, Service, 0, Mode(6, 6, 6))) return;
            AsSecondAccount(() => DatabaseFileRights.Create(Log, Filename));
            ReadList(Log).Should().BeNull();
            File.GetUnixFileMode(Log).Should().Be((UnixFileMode)0x1b6);
        }

        private static uint CurrentUser() => OperatingSystem.IsLinux() ? DatabaseUnixNative.Api.EffectiveUser() : 0;

        private static byte[] List(params (ushort Tag, ushort Permissions, uint Id)[] entries) => new byte[] { 2, 0, 0, 0 }
            .Concat(entries.SelectMany(x => BitConverter.GetBytes(x.Tag).Concat(BitConverter.GetBytes(x.Permissions)).Concat(BitConverter.GetBytes(x.Id)))).ToArray();

        private static Microsoft.Win32.SafeHandles.SafeFileHandle Open(string path) => Directory.Exists(path)
            ? DatabaseFileIdentity.OpenDirectory(path) : DatabaseFileIdentity.Open(path, readOnly: true, create: false);

        private static byte[] ReadList(string path)
        {
            using var file = Open(path);
            return AdmissionDirectory.ReadAccessAcl(file);
        }
    }
}
#endif
