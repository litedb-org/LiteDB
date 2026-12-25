using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    /// <summary>
    /// Released engines stored documents of any nesting depth. Such a file could not be opened any more, not even with
    /// AutoRebuild (#2981). DeepDocuments.zip was written by LiteDB 5.0.21 and 4.1.4, see tools/DeepDocumentFixture:
    /// 20 rows, of which four hold 302 or 2002 containers, with a member-path and a computed index.
    /// </summary>
    [Trait("Category", "RegressionSince5021")]
    public class LegacyDeepDocument_Tests
    {
        public static TheoryData<string, bool> Files => new TheoryData<string, bool>
        {
            { "v5.db", false }, { "v5.db", true }, { "v5-encrypted.db", false }, { "v5-encrypted.db", true }, { "v4.db", false }
        };

        [Theory]
        [MemberData(nameof(Files))]
        public void File_opens_with_every_document_whole(string entry, bool shared) => NestedDocuments.RunWithStack(1024, () =>
        {
            using var file = Extract(entry);
            using (var db = Open(file, entry, shared))
            {
                Verify(db);
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 21, ["name"] = "row21" });
                db.GetCollection("rows").Delete(21).Should().BeTrue();
                db.Checkpoint();
            }

            // the migrated file, and every document copied into a new one
            using (var db = Open(file, entry, shared))
            {
                Verify(db);
                db.Rebuild();
                Verify(db);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }
        });

        [Fact]
        public void Read_only_scan_leaves_the_file_unchanged()
        {
            using var file = Extract("v5.db");
            var before = File.ReadAllBytes(file.Filename);
            using (var db = new LiteDatabase($"filename={file.Filename};readonly=true;legacy index scan=true"))
            {
                Verify(db);
            }
            File.ReadAllBytes(file.Filename).Should().Equal(before);
        }

        [Fact]
        public void Deep_documents_can_be_filtered_deleted_and_replaced_but_not_written_back()
        {
            using var file = Extract("v5.db");
            using (var db = Open(file, "v5.db", false))
            {
                var rows = db.GetCollection("rows");

                // skips the deep value, and reads through it on the borrowed and the owning evaluator
                db.Execute("SELECT { name } FROM rows WHERE _id = 4").ToList().Single()["name"].AsString.Should().Be("row4");
                rows.Count("LENGTH(name) = 4").Should().Be(9);
                var path = string.Concat(Enumerable.Repeat(".next", 299));
                rows.Find("$.Value" + path + ".next.leaf = true").Select(x => x["_id"].AsDouble).Should().Equal(2, 5.5);
                rows.EnsureIndex("deep", "$.Value" + path + ".next.leaf").Should().BeTrue();
                rows.Find("$.Value" + path + ".next.leaf = true").Select(x => x["_id"].AsDouble).OrderBy(x => x).Should().Equal(2, 5.5);

                var deep = rows.FindById(2);
                deep["name"] = "changed";
                Action update = () => rows.Update(deep);
                update.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.DOCUMENT_MAX_DEPTH);
                Verify(db);

                deep["Value"] = 1;
                rows.Update(deep).Should().BeTrue();
                rows.Delete(4).Should().BeTrue();
            }

            using (var db = Open(file, "v5.db", false))
            {
                var rows = db.GetCollection("rows");
                rows.Count().Should().Be(19);
                rows.FindOne(Query.EQ("name", "changed"))["Value"].AsInt32.Should().Be(1);
                NestedDocuments.Depth(rows.FindById(3)).Should().Be(302);
            }
        }

        private static void Verify(LiteDatabase db)
        {
            var rows = db.GetCollection("rows");
            var all = rows.FindAll().ToDictionary(x => x["_id"].AsDouble);
            all.Count.Should().Be(20);

            for (var row = 1; row <= 20; row++)
            {
                var id = row == 5 ? 5.5 : row;
                all[id]["name"].AsString.Should().Be("row" + row);
                rows.FindOne(Query.EQ("name", "row" + row))["_id"].AsDouble.Should().Be(id);
                rows.Find("UPPER($.name) = 'ROW" + row + "'").Single()["_id"].AsDouble.Should().Be(id);

                var depth = row == 4 ? 2002 : row == 2 || row == 3 || row == 5 ? 302 : 0;
                if (depth == 0) all[id].ContainsKey("Value").Should().BeFalse();
                else
                {
                    NestedDocuments.Depth(all[id]).Should().Be(depth);
                    NestedDocuments.Depth(rows.FindById(all[id]["_id"])).Should().Be(depth);
                }
            }
        }

        private static LiteDatabase Open(TempFile file, string entry, bool shared) => new LiteDatabase(new ConnectionString
        {
            Filename = file.Filename,
            Password = entry == "v5-encrypted.db" ? "secret" : null,
            Upgrade = entry == "v4.db",
            Connection = shared ? ConnectionType.Shared : ConnectionType.Direct
        });

        private static TempFile Extract(string entry)
        {
            var file = new TempFile();
            using var archive = ZipFile.OpenRead(ArtifactFixtures.Path("DeepDocuments.zip"));
            archive.GetEntry(entry).ExtractToFile(file.Filename);
            return file;
        }
    }
}
