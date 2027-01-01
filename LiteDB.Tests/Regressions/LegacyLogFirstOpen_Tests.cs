using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Internals;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    /// <summary>
    /// The first writable open of a 5.x database has to bring everything its log holds into the
    /// database: not only documents, but new, dropped and multikey indexes, deletes, dropped and new
    /// collections, stored files and the user version, and nothing of a transaction that never
    /// committed. The logs were written by five released packages (tools/LegacyLogFixtures), and each
    /// package reads <see cref="LegacyLogContent.Expected"/> from its own pair.
    /// </summary>
    [Trait("Category", "IoSafety")]
    public partial class LegacyLogFirstOpen_Tests
    {
        /// <summary>DefaultShared is one-file Shared on .NET 8+ where the platform supports it.</summary>
        public enum Mode { Direct, DefaultShared, TwoFileShared }

        public static TheoryData<string, bool, Mode> Opens()
        {
            var data = new TheoryData<string, bool, Mode>();
            foreach (var version in LegacyLogContent.Versions)
            foreach (var encrypted in new[] { false, true })
            foreach (var mode in new[] { Mode.Direct, Mode.DefaultShared, Mode.TwoFileShared })
                data.Add(version, encrypted, mode);
            return data;
        }

        public static TheoryData<string, bool> Pairs()
        {
            var data = new TheoryData<string, bool>();
            foreach (var version in LegacyLogContent.Versions)
            foreach (var encrypted in new[] { false, true })
                data.Add(version, encrypted);
            return data;
        }

        [Theory]
        [MemberData(nameof(Opens))]
        public void First_open_brings_the_whole_log_into_the_database(string version, bool encrypted, Mode mode)
        {
            using var file = new LegacyLogPair(version, encrypted);
            for (var open = 0; open < 2; open++)
            {
                using var db = file.Open(mode);
                LegacyLogContent.Read(db).Should().Equal(LegacyLogContent.Expected(), "open #{0}", open);
            }

            using (var db = file.Open(mode))
            {
                var items = db.GetCollection("items");
                // The unique index that the log changed and the one that it created still refuse duplicates.
                foreach (var code in new[] { "base-002", "updated-010", "log-041" })
                    Refused(() => items.Insert(new BsonDocument { ["_id"] = 1000, ["code"] = code }));
                Refused(() => db.GetCollection("fresh").Insert(new BsonDocument { ["_id"] = 1000, ["key"] = "k12" }));
                // Keys and ids that the log removed, or never committed, are free.
                foreach (var id in new[] { 10, 21, 900 })
                {
                    items.Upsert(LegacyLogContent.Item(id, "base"));
                    items.Delete(id).Should().BeTrue();
                }
                items.Insert(LegacyLogContent.Item(10, "updated"));
                db.Checkpoint();
            }

            // The data file alone holds everything now.
            using var alone = new TempFile();
            File.Copy(file.Filename, alone.Filename, true);
            using (var db = new LiteDatabase(new ConnectionString { Filename = alone.Filename, Password = file.Password }))
                LegacyLogContent.Read(db).Should().Equal(LegacyLogContent.Expected());
        }

        /// <summary>Control: without the log the data file is the older state, so the log is what the other tests read.</summary>
        [Theory]
        [MemberData(nameof(Pairs))]
        public void Without_its_log_the_data_file_has_the_older_state(string version, bool encrypted)
        {
            using var file = new LegacyLogPair(version, encrypted);
            File.Delete(file.LogName);
            using var db = file.Open(Mode.Direct);
            db.GetCollectionNames().Should().BeEquivalentTo("items", "gone", "_files", "_chunks");
            db.GetCollection("items").FindAll().Select(x => x["code"].AsString).Should()
                .BeEquivalentTo(Enumerable.Range(1, 40).Select(id => "base-" + id.ToString("000")));
            db.GetCollection("$indexes").Find("collection = 'items'").Select(x => x["name"].AsString).Should()
                .BeEquivalentTo("_id", "code", "lower", "tags", "dropped");
            db.FileStorage.FindAll().Select(x => x.Id).Should().BeEquivalentTo("kept", "removed");
            db.UserVersion.Should().Be(1);
        }

        [Theory]
        [MemberData(nameof(Pairs))]
        public void Every_crash_image_of_the_first_open_still_has_the_whole_log(string version, bool encrypted)
        {
            using var file = new LegacyLogPair(version, encrypted);
            var expected = LegacyLogContent.Expected();
            using var device = new IndexMigrationCrashDevice(File.ReadAllBytes(file.Filename), File.ReadAllBytes(file.LogName));
            using (var db = Open(device.Data, device.Log, file.Password))
                LegacyLogContent.Read(db).Should().Equal(expected);
            device.Armed = false;
            foreach (var stream in new[] { "data", "log" })
                device.Images.Select(x => x.Event).Should().Contain(x => x.StartsWith("migration:" + stream + "."), "the open writes both files");

            foreach (var image in device.Images)
            {
                using var data = ChecksumTestFiles.Copy(image.Data);
                using var log = ChecksumTestFiles.Copy(image.Log);
                for (var open = 0; open < 2; open++)
                {
                    using var db = Open(data, log, file.Password);
                    Enumerable.SequenceEqual(LegacyLogContent.Read(db), expected).Should().BeTrue("open #{0} after a crash at {1} must have the whole log", open, image.Event);
                }
            }
        }

        private static LiteDatabase Open(Stream data, Stream log, string password) =>
            new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = log, Password = password }));

        private static void Refused(Action write) =>
            write.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);

        private sealed class LegacyLogPair : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            internal string Filename => _file.Filename;
            internal string LogName => FileHelper.GetLogFile(Filename);
            internal string Password { get; }

            internal LegacyLogPair(string version, bool encrypted)
            {
                Password = encrypted ? LegacyLogContent.Password : null;
                var name = version + (encrypted ? "-encrypted" : "-plain");
                using var zip = ZipFile.OpenRead(ArtifactFixtures.Path(LegacyLogContent.Archive));
                zip.GetEntry(name + ".db").ExtractToFile(Filename, true);
                zip.GetEntry(name + "-log.db").ExtractToFile(LogName, true);
            }

            internal LiteDatabase Open(Mode mode)
            {
                var connection = new ConnectionString
                {
                    Filename = Filename, Password = Password,
                    Connection = mode == Mode.Direct ? ConnectionType.Direct : ConnectionType.Shared
                };
                if (mode == Mode.TwoFileShared) connection.SharedOneFile = false;
                return new LiteDatabase(connection);
            }

            public void Dispose()
            {
                File.Delete(LogName);
                _file.Dispose();
            }
        }
    }
}
