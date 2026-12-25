using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A Shared connection reads on a read-only snapshot, which cannot mark a damaged file. The connection repeats the
    /// failed read with a writable engine.
    /// </summary>
    public class Issue2953_Shared_Tests
    {
        private const int Count = 2000;
        private const int Damaged = 1900;

        [Theory]
        [InlineData(0)]
        [InlineData(3)]
        public void Damage_is_marked_although_a_later_read_uses_the_same_snapshot(int warmUps)
        {
            using var file = new TempFile();
            Save(file.Filename);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                var others = db.GetCollection("others");
                for (var i = 0; i < warmUps; i++) others.FindById(1)["_id"].AsInt32.Should().Be(1);

                Issue2953_Tests.AssertDamage(Record.Exception(() =>
                {
                    foreach (var row in db.GetCollection("rows").FindAll()) others.FindById(1)["_id"].AsInt32.Should().Be(1);
                }));
            }

            AssertMarked(file.Filename);
        }

        [Fact]
        public void Damage_is_marked_after_the_same_query_became_a_write()
        {
            using var file = new TempFile();
            Save(file.Filename);
            var before = 0;

            using (var engine = new SharedEngine(new EngineSettings { Filename = file.Filename }))
            {
                var query = new Query();
                using (var reader = engine.Query("rows", query))
                {
                    query.Into = "copy";
                    query.IntoAutoId = BsonAutoId.Int32;
                    query.Limit = 10;
                    Issue2953_Tests.AssertDamage(Record.Exception(() => { while (reader.Read()) before++; }));
                }
            }

            before.Should().BeGreaterThan(0);
            AssertMarked(file.Filename);
            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared, autoRebuild: true);
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            rebuilt.GetCollection("rows").Count().Should().Be(Count - 1);
            rebuilt.CollectionExists("copy").Should().BeFalse("the repeated read must not write");
        }

        [Fact]
        public void Damage_is_marked_with_a_read_transformation()
        {
            using var file = new TempFile();
            Save(file.Filename);
            var calls = 0;
            var settings = new EngineSettings { Filename = file.Filename, ReadTransform = (_, value) => { calls++; return value; } };

            using (var engine = new SharedEngine(settings))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() =>
                {
                    using var reader = engine.Query("rows", new Query());
                    while (reader.Read()) { }
                }));
                calls = 0;
            }

            calls.Should().Be(0, "nobody asked for the repeated read");
            AssertMarked(file.Filename);
        }

        [Fact]
        public void A_later_read_that_fails_otherwise_does_not_hide_the_damage()
        {
            using var file = new TempFile();
            Save(file.Filename);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                for (var i = 0; i < 3; i++) db.GetCollection("others").FindById(1)["_id"].AsInt32.Should().Be(1);
                using var failing = db.Execute("SELECT { x: 5 % (1500 - _id), p } FROM rows");
                failing.Read().Should().BeTrue();
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection("rows").FindAll().Count()));
                Record.Exception(() => failing.Dispose());
            }

            AssertMarked(file.Filename);
        }

        [Fact]
        public void Dispose_does_not_create_a_file_when_the_damaged_one_was_moved()
        {
            using var file = new TempFile();
            using var aside = new TempFile();
            Save(file.Filename);

            using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => db.GetCollection("rows").FindAll().Count()));
                File.Delete(aside.Filename);
                WindowsFileRelease.Retry(() => File.Move(file.Filename, aside.Filename));
            }

            File.Exists(file.Filename).Should().BeFalse();
        }

        [Fact]
        public void A_query_that_writes_a_file_is_not_repeated()
        {
            using var file = new TempFile();
            Save(file.Filename);
            var output = Path.Combine(Path.GetTempPath(), "issue2953-" + Guid.NewGuid().ToString("N") + ".json");

            try
            {
                using (var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Shared))
                {
                    var target = output.Replace('\\', '/');
                    var error = Record.Exception(() => db.Execute($"SELECT $ FROM $query(\"SELECT $ INTO $file({{ filename: '{target}', overwriteFile: true }}) FROM rows\")").ToArray());
                    Issue2953_Tests.AssertDamage(error);
                    File.WriteAllText(output, "mine");
                }

                File.ReadAllText(output).Should().Be("mine");
            }
            finally
            {
                File.Delete(output);
            }
        }

        private static void AssertMarked(string filename) =>
            File.ReadAllBytes(filename)[HeaderPage.P_INVALID_DATAFILE_STATE].Should().Be(1);

        /// <summary>A file without page checksums, where one row near the end is damaged.</summary>
        private static void Save(string filename)
        {
            using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { Filename = filename, CompactStorage = CompactStorageMode.Legacy })))
            {
                db.GetCollection("others").Insert(new BsonDocument { ["_id"] = 1 });
                db.GetCollection("rows").Insert(Enumerable.Range(1, Count).Select(x => new BsonDocument { ["_id"] = x, ["name"] = "name-" + x, ["p"] = new string('p', 900) }));
                db.Checkpoint();
            }
            var bytes = File.ReadAllBytes(filename);
            var marker = System.Text.Encoding.ASCII.GetBytes("name-" + Damaged + "\0");
            var at = Enumerable.Range(0, bytes.Length / PAGE_SIZE).SelectMany(x => Enumerable.Range(x * PAGE_SIZE + 32, PAGE_SIZE - 64))
                .First(x => bytes[x] == marker[0] && marker.SequenceEqual(bytes.Skip(x).Take(marker.Length)));
            // the length of the text
            new BufferSlice(bytes, 0, bytes.Length).Write(-5, at - 4);
            var page = at / PAGE_SIZE * PAGE_SIZE;
            PageChecksum.Write(new BufferSlice(bytes, page, PAGE_SIZE));
            File.WriteAllBytes(filename, bytes);
        }
    }
}
