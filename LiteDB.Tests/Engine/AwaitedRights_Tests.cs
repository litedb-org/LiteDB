#if NET8_0_OR_GREATER && (DEBUG || TESTING)
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Unix: what another account has created just now is closed to this one until it has its rights, a moment later.
    /// One account runs these tests, so it takes its own rights away. They say nothing for root, who needs none.
    /// </summary>
    public class AwaitedRights_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-await-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public AwaitedRights_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose() => Directory.Delete(_directory, true);

        private static bool NoRights => OperatingSystem.IsWindows() || DatabaseUnixNative.Api.EffectiveUser() == 0;

        // The rights arrive while the open runs.
        private static void Later(string path, UnixFileMode rights, Action open)
        {
            using var started = new ManualResetEventSlim();
            var other = Task.Factory.StartNew(() =>
            {
                started.Wait();
                Thread.Sleep(100);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, rights);
            }, TaskCreationOptions.LongRunning);
            started.Set();
            try { open(); }
            finally { other.Wait(); }
        }

        private const UnixFileMode Owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        [Theory]
        [InlineData("-lock")]
        [InlineData("-shm")]
        public void An_open_waits_for_the_rights_of_a_new_file(string suffix)
        {
            if (NoRights || OperatingSystem.IsWindows()) return;
            using (var db = new LiteDatabase(Filename)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            var path = Filename + suffix;
            File.Exists(path).Should().BeFalse();
            File.WriteAllBytes(path, Array.Empty<byte>());
            File.SetUnixFileMode(path, 0);
            Later(path, Owner, () =>
            {
                using var db = new LiteDatabase("connection=shared;filename=" + Filename);
                db.GetCollection("docs").Count().Should().Be(1);
            });
        }

        /// <summary>First the directory may not be searched, then it may not be written.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void An_open_waits_for_the_rights_of_a_new_admission_directory(bool searchable)
        {
            if (NoRights || OperatingSystem.IsWindows()) return;
            var path = Path.Combine(_directory, ".litedb-admission");
            Directory.CreateDirectory(path);
            File.SetUnixFileMode(path, searchable ? UnixFileMode.UserRead | UnixFileMode.UserExecute : 0);
            Later(path, Owner | UnixFileMode.UserExecute, () =>
            {
                using var db = new LiteDatabase(Filename);
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            });
            Directory.GetFiles(path).Should().NotBeEmpty("the lock file of the path was made there");
        }

        /// <summary>
        /// A process that was killed before it gave a new file its rights leaves it closed to the other accounts. Nobody
        /// may guess what they should be, so the error says what to do.
        /// </summary>
        [Theory]
        [InlineData("-lock")]
        [InlineData("-shm")]
        [InlineData(".litedb-admission")]
        public void A_file_that_never_got_its_rights_is_refused_with_what_to_do(string name)
        {
            if (NoRights || OperatingSystem.IsWindows()) return;
            var directory = name[0] == '.';
            var path = directory ? Path.Combine(_directory, name) : Filename + name;
            if (directory) Directory.CreateDirectory(path);
            else
            {
                using (var db = new LiteDatabase(Filename)) db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
                File.WriteAllBytes(path, Array.Empty<byte>());
            }
            Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
            File.SetUnixFileMode(path, 0);
            Action open = () => new LiteDatabase("connection=shared;filename=" + Filename).Dispose();
            open.Should().Throw<Exception>().Which.ToString().Should().Contain("chmod");
            File.SetUnixFileMode(path, Owner | (directory ? UnixFileMode.UserExecute : 0));
            open.Should().NotThrow();
        }

        /// <summary>Lock files are created in the directory and looked up there; nothing needs its list.</summary>
        [Fact]
        public void An_admission_directory_that_may_not_be_listed_costs_no_wait()
        {
            if (NoRights || OperatingSystem.IsWindows()) return;
            var path = Path.Combine(_directory, ".litedb-admission");
            Directory.CreateDirectory(path);
            File.SetUnixFileMode(path, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (var warm = new LiteDatabase(Path.Combine(_directory, "warm.db"))) { }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 4; i++) using (var db = new LiteDatabase(Path.Combine(_directory, i + ".db"))) { }
            var elapsed = clock.Elapsed;
            File.SetUnixFileMode(path, Owner | UnixFileMode.UserExecute);
            elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1.5), "each wait takes half a second");
        }

        /// <summary>Root would give the file behind it to the owner of the database.</summary>
        [Fact]
        public void Rights_are_not_copied_to_a_file_with_another_name()
        {
            if (OperatingSystem.IsWindows()) return;
            File.WriteAllText(Filename, "data");
            File.SetUnixFileMode(Filename, Owner | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            string foreign = Path.Combine(_directory, "foreign"), planted = Path.Combine(_directory, "planted"), plain = Path.Combine(_directory, "plain");
            foreach (var path in new[] { foreign, plain })
            {
                File.WriteAllText(path, "secret");
                File.SetUnixFileMode(path, Owner);
            }
            using (var process = System.Diagnostics.Process.Start("ln", new[] { foreign, planted })) process.WaitForExit();
            File.Exists(planted).Should().BeTrue();
            DatabaseFileRights.Copy(planted, Filename);
            DatabaseFileRights.Copy(plain, Filename);
            File.GetUnixFileMode(foreign).Should().Be(Owner);
            File.GetUnixFileMode(plain).Should().Be(File.GetUnixFileMode(Filename));
        }

        /// <summary>An interrupted rebuild can leave no data file, and its recovery creates files that other accounts need.</summary>
        [Fact]
        public void Without_a_data_file_the_marker_of_the_rebuild_says_the_rights()
        {
            if (OperatingSystem.IsWindows()) return;
            var mode = Owner | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
            var marker = LiteDB.Engine.RebuildRecovery.GetMarkerFilename(Filename);
            File.WriteAllText(marker, "marker");
            File.SetUnixFileMode(marker, mode);
            DatabaseFileRights.Create(Filename + "-shm", Filename);
            File.GetUnixFileMode(Filename + "-shm").Should().Be(mode);
        }
    }
}
#endif
