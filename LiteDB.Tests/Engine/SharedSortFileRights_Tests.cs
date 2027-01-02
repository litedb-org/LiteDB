#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A sort that does not fit into memory writes the sorted values to a file. In Shared mode that was a file in the
    /// temp folder that every account could read, and it stayed there after a kill.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class SharedSortFileRights_Tests : IDisposable
    {
        private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        private const UnixFileMode Closed = UnixFileMode.UserRead | UnixFileMode.UserExecute;
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-sort-rights-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "x.db");

        public SharedSortFileRights_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(Filename);
            db.GetCollection("d").InsertBulk(Enumerable.Range(1, 60000)
                .Select(i => new BsonDocument { ["_id"] = i, ["x"] = i * 7919L % 1000003 + new string('s', 220) }));
        }

        public void Dispose()
        {
            LiteDatabase.ReleaseAllIdle();
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_directory, Closed | UnixFileMode.UserWrite);
            Directory.Delete(_directory, true);
        }

        [Theory]
        [InlineData("Direct")]
        [InlineData("Shared")]
        [InlineData("Shared;Shared One File=false")]
        public void The_sort_file_is_beside_the_database_with_its_rights(string connection)
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Filename, Private);
            using (var db = new LiteDatabase("Filename=" + Filename + ";Connection=" + connection))
            {
                // Two results at once: they share the file of one snapshot, or have one each.
                using var one = db.GetCollection("d").Query().OrderBy("x").Select("{x}").ExecuteReader();
                using var two = db.GetCollection("d").Query().OrderByDescending("x").Select("{x}").ExecuteReader();
                one.Read().Should().BeTrue();
                two.Read().Should().BeTrue();
                string.CompareOrdinal(one.Current["x"].AsString, two.Current["x"].AsString).Should().BeLessThan(0);
                if (OperatingSystem.IsLinux())
                {
                    var files = SortFiles();
                    files.Should().NotBeEmpty().And.OnlyContain(x => x.Target.EndsWith(" (deleted)"), "a killed process must leave nothing");
                    foreach (var file in files) File.GetUnixFileMode(file.Handle).Should().Be(Private);
                }
            }
            Directory.GetFiles(_directory, "*-tmp-*").Should().BeEmpty();
        }

        /// <summary>The sort file was x-tmp.db, and closing deleted that name, whatever it held.</summary>
        [Theory]
        [InlineData("Direct")]
        [InlineData("Direct;ReadOnly=true")]
        [InlineData("Shared")]
        [InlineData("Shared;Shared One File=false")]
        public void Another_database_with_the_former_name_of_the_sort_file_stays(string connection)
        {
            var other = Path.Combine(_directory, "x-tmp.db");
            using (var db = new LiteDatabase(other)) db.GetCollection("mine").Insert(new BsonDocument { ["_id"] = 1 });
            var before = File.ReadAllBytes(other);

            using (var db = new LiteDatabase("Filename=" + Filename + ";Connection=" + connection))
                db.GetCollection("d").Query().OrderBy("x").Select("{x}").ToEnumerable().Count().Should().Be(60000);

            File.ReadAllBytes(other).Should().Equal(before);
        }

        /// <summary>Two processes that only read share the database, but not a sort file.</summary>
        [Fact]
        public void Two_read_only_engines_sort_without_disturbing_each_other()
        {
            var settings = Enumerable.Range(0, 2).Select(_ => new EngineSettings { Filename = Filename, ReadOnly = true, BypassDirectHost = true }).ToArray();
            using var one = new LiteDatabase(new LiteEngine(settings[0]));
            using var two = new LiteDatabase(new LiteEngine(settings[1]));
            using (var up = one.GetCollection("d").Query().OrderBy("x").Select("{x}").ToEnumerable().GetEnumerator())
            {
                up.MoveNext().Should().BeTrue();
                var last = up.Current["x"].AsString;
                var count = 1;
                // sorts, and closes its engine, while the first one still reads its own sort
                two.GetCollection("d").Query().OrderByDescending("x").Select("{x}").ToEnumerable().Count().Should().Be(60000);
                two.Dispose();
                for (; up.MoveNext(); count++)
                {
                    string.CompareOrdinal(last, up.Current["x"].AsString).Should().BeLessOrEqualTo(0);
                    last = up.Current["x"].AsString;
                }
                count.Should().Be(60000);
            }
        }

        [Fact]
        public void Without_the_right_to_create_files_beside_the_database_the_temp_file_is_private()
        {
            if (!OperatingSystem.IsLinux()) return;
            using var stream = TempStream.Beside(Filename);
            File.SetUnixFileMode(_directory, Closed);
            try { File.WriteAllText(Path.Combine(_directory, "probe"), ""); return; } // root may do everything
            catch (UnauthorizedAccessException) { }
            stream.Seek(20 * 1024 * 1024, SeekOrigin.Begin);
            stream.InDisk.Should().BeTrue();
            Path.GetDirectoryName(stream.Filename).Should().Be(Path.GetTempPath().TrimEnd('/'));
            File.GetUnixFileMode(stream.Filename).Should().Be(Private);
        }

        // The open sort files of this process, by what the system says about its handles.
        private (string Handle, string Target)[] SortFiles() => Directory.GetFileSystemEntries("/proc/self/fd")
            .Select(handle => (handle, new FileInfo(handle).LinkTarget ?? ""))
            .Where(x => x.Item2.StartsWith(Path.Combine(_directory, "x-tmp-"))).ToArray();
    }
}
#endif
