#if !NETFRAMEWORK
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Internals;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// macOS keeps native admission in a lock file next to the database, which a volume mounted read-only (a database
    /// shipped in a .dmg) cannot get. The volume itself keeps every writer out, whatever the mode bits of the file are.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class MacReadOnlyVolume_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "mac-readonly-" + Guid.NewGuid().ToString("N"));
        private string Volume => Path.Combine(_directory, "volume");
        private bool _attached;

        public MacReadOnlyVolume_Tests() { Directory.CreateDirectory(this.Volume); }

        public void Dispose()
        {
            if (_attached) this.Detach();
            Directory.Delete(_directory, true);
        }

        private static void Hdiutil(params string[] arguments)
        {
            using var process = Process.Start(new ProcessStartInfo("hdiutil", arguments) { RedirectStandardOutput = true });
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.Should().Be(0, "hdiutil " + string.Join(" ", arguments));
        }

        private void Attach(params string[] options)
        {
            Hdiutil(new[] { "attach", "-nobrowse", "-mountpoint", this.Volume }.Concat(options).Append(Path.Combine(_directory, "image.dmg")).ToArray());
            _attached = true;
        }

        private void Detach()
        {
            Hdiutil("detach", this.Volume, "-force");
            _attached = false;
        }

        [Theory]
        [InlineData("APFS")]
        [InlineData("HFS+")]
        [InlineData("ExFAT")]
        [InlineData("MS-DOS FAT32")]
        public async Task A_database_with_ordinary_rights_opens_read_only(string format)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) return;
            Hdiutil("create", "-size", "64m", "-fs", format, "-volname", "LITEDBRO", Path.Combine(_directory, "image.dmg"));
            var database = Path.Combine(this.Volume, "x.db");
            this.Attach();
            using (var db = new LiteDatabase(database))
                db.GetCollection("docs").Insert(Enumerable.Range(1, 100).Select(id => new BsonDocument { ["_id"] = id }));
            (File.GetUnixFileMode(database) & UnixFileMode.UserWrite).Should().Be(UnixFileMode.UserWrite);
            Directory.Delete(Path.Combine(this.Volume, ".litedb-admission"), true); // a shipped image does not have it
            this.Detach();
            this.Attach("-readonly");

            using (var first = new LiteDatabase("ReadOnly=true;Filename=" + database))
            using (var second = new LiteDatabase("ReadOnly=true;Filename=" + database))
            {
                first.GetCollection("docs").Count().Should().Be(100);
                second.GetCollection("docs").Count().Should().Be(100);
                await MvccProcess.Run("direct-host-readonly-direct-open", database, null);
                // The same seen from here: another opener's lock, on the file itself.
                using var other = new DatabaseFileLock(DatabaseFileIdentity.CanonicalPath(database), true, false, readOnlyFallback: true, admission: true);
                other.LocksDataFile.Should().BeTrue();
                other.Admit(shared: false);
            }
            Exception refusal = Record.Exception(() => { using var db = new LiteDatabase(database); });
            refusal.Should().NotBeNull("nobody can write on this volume");
            File.Exists(database).Should().BeTrue();
        }
    }
}
#endif
