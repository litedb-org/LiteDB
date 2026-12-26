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
            var next = new BsonDocument();
            rows.Insert(next);
            rows.FindById(next["_id"])["_id"].Should().Be(next["_id"]);
        }

        [Theory]
        [InlineData("$.n", 0x7F)]
        [InlineData("$.n", 0xFF)]
        [InlineData("$.t[*]", 0x7F)]
        [InlineData("$.a % $.b", 0)]
        [InlineData("$.a / $.m", 0)]
        [InlineData("FIRST($.t[*])", 'x')]
        [InlineData("IIF($.ok, $.a, 0)", 'x')]
        public void A_value_that_no_index_can_have_is_damage(string expression, int value)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                db.GetCollection("a").EnsureIndex("x", expression);
                db.GetCollection("a").Insert(Enumerable.Range(1, 40).Select(x => new BsonDocument
                {
                    ["_id"] = x, ["n"] = BsonValue.Null, ["t"] = new BsonArray(BsonValue.Null), ["a"] = 7, ["b"] = 4, ["m"] = 4m, ["ok"] = true
                }));
            }, Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).First();
            var at = expression.StartsWith("$.t") ? DamagedLegacyFile.Find(page, "\n0\0") :
                expression.EndsWith("$.b") ? DamagedLegacyFile.Find(page, "\u0010b\0") + 3 :
                expression.EndsWith("$.m") ? DamagedLegacyFile.Find(page, "\u0013m\0") + 3 :
                expression.StartsWith("FIRST") ? DamagedLegacyFile.Find(page, "\u0004t\0") + 1 :
                expression.StartsWith("IIF") ? DamagedLegacyFile.Find(page, "ok\0") :
                DamagedLegacyFile.Find(page, "\nn\0");
            page[at] = (byte)value;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Issue2953_Tests.AssertDamage(Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose()));

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            rebuilt.GetCollection("a").Count().Should().Be(40);
            rebuilt.GetCollection("_rebuild_errors").FindAll().Should().ContainSingle(x => x["message"].AsString.StartsWith("Index 'x' of collection 'a' is not rebuilt"));
        }

        [Theory]
        [InlineData("LOWER($.name)", 3, 0)]
        [InlineData("LOWER($.name)", 14, 128)]
        [InlineData("$.tags[*]", 10, 128)]
        public void An_index_that_a_damaged_byte_made_unique_is_not_rebuilt(string expression, int offset, int value)
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db =>
            {
                var rows = db.GetCollection("a");
                rows.EnsureIndex("n", "$.n");
                rows.EnsureIndex("x", expression);
                rows.Insert(Enumerable.Range(1, 40).Select(x => new BsonDocument { ["_id"] = x, ["n"] = x, ["name"] = "Name " + x, ["tags"] = new BsonArray { 1, x } }));
            }, Collation.Default);
            var page = Enumerable.Range(0, bytes.Length / PAGE_SIZE).Select(x => new BufferSlice(bytes, x * PAGE_SIZE, PAGE_SIZE))
                .Single(x => x[BasePage.P_PAGE_TYPE] == (byte)PageType.Collection);
            page[DamagedLegacyFile.Find(page, expression + "\0") + offset] = (byte)value;
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Issue2953_Tests.AssertDamage(Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose()));

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            rebuilt.GetCollection("a").Count().Should().Be(40);
            rebuilt.Execute("SELECT $ FROM $indexes WHERE collection = 'a'").ToArray().Select(x => x["name"].AsString).Should().BeEquivalentTo("_id", "n");
            rebuilt.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString)
                .Should().ContainSingle(x => x.Contains("Index 'x' of collection 'a', which is not rebuilt, is damaged"));
        }

        [Fact]
        public void A_slot_that_leads_to_another_document_is_damage_and_no_duplicate_key()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 40)
                .Select(x => new BsonDocument { ["_id"] = x, ["n"] = x })), Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).First();
            page.Write(page.ReadUInt16(BasePage.CalcPositionAddr(7)), BasePage.CalcPositionAddr(3));
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Issue2953_Tests.AssertDamage(Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose()));

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
            rebuilt.GetCollection("a").FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(1, 40).Where(x => x != 4));
        }

        [Fact]
        public void A_transaction_ID_that_no_engine_reaches_is_damage()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(1, 40)
                .Select(x => new BsonDocument { ["_id"] = x })), Collation.Default);
            var page = new BufferSlice((byte[])bytes.Clone(), Issue2953_Reports_Tests.DataPages(bytes).First().Offset, PAGE_SIZE);
            page.Write(uint.MaxValue, BasePage.P_TRANSACTION_ID);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var log = FileHelper.GetLogFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);
            File.WriteAllBytes(log, page.ToArray());
            try
            {
                Issue2953_Tests.AssertDamage(Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose()));

                using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
                rebuilt.GetCollection("a").Count().Should().Be(40);
                rebuilt.GetCollection("_rebuild_errors").FindAll().Should().ContainSingle(x => x["message"].AsString.StartsWith("Log page 0 has an impossible transaction ID"));
            }
            finally
            {
                foreach (var left in Directory.GetFiles(Path.GetDirectoryName(log), Path.GetFileNameWithoutExtension(log) + "*")) File.Delete(left);
            }
        }

        [Fact]
        public void An_id_that_swallows_the_next_field_costs_one_document()
        {
            var bytes = Issue2953_Reports_Tests.Legacy(db => db.GetCollection("a").Insert(Enumerable.Range(10, 5)
                .Select(x => new BsonDocument { ["_id"] = "id-" + x, ["p"] = new string('p', 1100), ["n"] = x })), Collation.Default);
            var page = Issue2953_Reports_Tests.DataPages(bytes).First();
            var id = DamagedLegacyFile.Find(page, "id-10\0");
            page.Write(6 + 1 + 2 + 4 + 1101, id - 4);
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            File.WriteAllBytes(file.Filename, bytes);

            Issue2953_Reports_Tests.Rebuild(file.Filename).Should().ContainSingle(x => x.StartsWith("Document \"id-10\" at ") && x.Contains("is lost"));

            using var rebuilt = Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct);
            rebuilt.GetCollection("a").FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(new[] { 11, 12, 13, 14 });
        }

        internal static void Save(string filename, string password, byte[] pages)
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
