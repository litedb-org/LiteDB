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
    /// <summary>A damaged number is still a number, but nothing that can be stored: it must not stop the rebuild.</summary>
    public class Issue2953_Values_Tests
    {
        [Theory]
        [InlineData("$.d * 2", null)]
        [InlineData("INT32($.d)", null)]
        [InlineData("$.d * 2", "secret")]
        public void A_value_that_an_index_cannot_evaluate_costs_the_index_only(string expression, string password)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").EnsureIndex("x", expression);
                db.GetCollection("a").EnsureIndex("n", "$.n");
                db.GetCollection("a").Insert(Enumerable.Range(1, 40).Select(x => new BsonDocument { ["_id"] = x, ["d"] = x + 0.5, ["n"] = x }));
            }, Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).First();
            page[DamagedLegacyFile.Find(page, "\u0001d\0") + 10] = 0x7a;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            Save(file.Filename, password, bytes);

            for (var i = 0; i < 2; i++)
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct).Dispose()));
            }

            using var rebuilt = Issue2953_Tests.Open(file.Filename, password, ConnectionType.Direct, autoRebuild: true);
            rebuilt.GetCollection("a").Count().Should().Be(40);
            rebuilt.GetCollection("a").Find(Query.GTE("n", 21)).Count().Should().Be(20);
            rebuilt.Execute("SELECT $ FROM $indexes WHERE collection = 'a'").ToArray().Select(x => x["name"].AsString).Should().BeEquivalentTo("_id", "n");
            rebuilt.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString)
                .Should().ContainSingle(x => x.StartsWith("Index 'x' of collection 'a' is not rebuilt, because it cannot hold document 1: "));
        }

        [Theory]
        [InlineData("double")]
        [InlineData("not a number")]
        [InlineData("decimal")]
        public void A_damaged_id_beyond_Int64_does_not_stop_the_rebuild(string type)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 40)
                .Select(x => new BsonDocument { ["_id"] = type == "decimal" ? (BsonValue)(x + 0.5m) : x + 0.5, ["n"] = x })), Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).First();
            var id = DamagedLegacyFile.Find(page, "_id\0") + 4;
            if (type == "double") page[id + 7] = 0x7a;
            // The high part of the number, or the exponent of a NaN
            else if (type == "decimal") page[id + 11] = 0x10;
            else page.Write(double.NaN, id);
            bytes[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            using var db = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);

            var rows = db.GetCollection("a");
            rows.FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 40));
            db.GetCollection("_rebuild_errors").Count("$.message LIKE '%the primary key has another _id for it%'").Should().Be(1);
            // Neither does it stop later inserts
            rows.Insert(new BsonDocument { ["_id"] = 100 });
            rows.FindById(100)["_id"].AsInt32.Should().Be(100);
        }

        private static void Save(string filename, string password, byte[] pages)
        {
            using var data = new MemoryStream();
            using (var factory = new StreamFactory(data, password))
            using (var stream = factory.GetStream(true, false))
            {
                stream.Position = 0;
                stream.Write(pages, 0, pages.Length);
                stream.Flush();
            }
            File.WriteAllBytes(filename, data.ToArray());
        }
    }
}
