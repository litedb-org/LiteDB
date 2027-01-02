using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// An index expression over the whole document (<c>$</c>) needs every field. Creating the index
    /// read no field at all, so documents that existed before it were indexed as empty documents.
    /// </summary>
    public class WholeDocumentIndex_Tests
    {
        [Theory]
        [InlineData("KEYS($)", "ANY = 'a'", CompactStorageMode.Auto)]
        [InlineData("KEYS($)", "ANY = 'a'", CompactStorageMode.Legacy)]
        [InlineData("VALUES($)", "ANY = 5", CompactStorageMode.Auto)]
        [InlineData("COUNT(KEYS($))", "= 4", CompactStorageMode.Auto)]
        [InlineData("STRING($)", "LIKE '%shared%'", CompactStorageMode.Auto)]
        [InlineData("MAP($.list[*] => COUNT(KEYS($)))", "ANY = 4", CompactStorageMode.Auto)]
        [InlineData("$.name + COUNT(KEYS($))", "= 'shared4'", CompactStorageMode.Auto)]
        public void Documents_from_before_and_after_the_index_are_found_alike(string expression, string predicate, CompactStorageMode storage)
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, CompactStorage = storage }))
            {
                var indexed = db.GetCollection("indexed");
                var plain = db.GetCollection("plain");
                foreach (var rows in new[] { indexed, plain }) rows.Insert(Enumerable.Range(1, 5).Select(Row));
                indexed.EnsureIndex("whole", expression);
                foreach (var rows in new[] { indexed, plain }) rows.Insert(Enumerable.Range(6, 5).Select(Row));
                Check(db);
            }
            using (var db = new LiteDatabase(file.Filename)) Check(db);

            void Check(ILiteDatabase db)
            {
                var query = db.GetCollection("indexed").Query().Where(expression + " " + predicate);
                query.GetPlan()["index"]["name"].AsString.Should().Be("whole");
                var expected = Ids(db.GetCollection("plain").Query().Where(expression + " " + predicate));
                expected.Should().HaveCount(10);
                Ids(query).Should().Equal(expected);
                query.Select("name").ToArray().Should().OnlyContain(x => x["name"] == "shared");
            }
        }

        [Fact]
        public void A_unique_index_sees_the_real_documents()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(Enumerable.Range(1, 3).Select(Row));
            rows.EnsureIndex("whole", "STRING($)", true).Should().BeTrue("the documents differ in _id");
            rows.Count().Should().Be(3);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(1)]
        public void A_vector_index_sees_the_real_documents(int? limit)
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["a"] = 1, ["b"] = 1, ["c"] = 1 });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["a"] = 1 });
            var vector = BsonExpression.Create("[COUNT(KEYS($)), 1]");
            rows.EnsureIndex("whole", vector, new VectorIndexOptions(2, VectorDistanceMetric.Euclidean));
            var query = rows.Query().WhereNear(vector, new[] { 4f, 1f }, 0.5).Select("_id");
            var ids = (limit.HasValue ? query.Limit(limit.Value) : query).ToArray();
            ids.Select(x => x["_id"].AsInt32).Should().Equal(1);
        }

        [Fact]
        public void Wrong_keys_of_a_prerelease_file_are_repaired_on_open()
        {
            using var file = OrderedIndexFixtures.Create(null, engine =>
            {
                // The prerelease stored the keys of empty documents.
                engine.Insert("rows", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
                engine.EnsureIndex("rows", "whole", "KEYS($)", false);
                OrderedIndexFixtures.ReplaceDocument(engine, "rows", Row(1));
            });
            using var db = new LiteDatabase(file.Filename);
            var query = db.GetCollection("rows").Query().Where("KEYS($) ANY = 'a'");
            query.GetPlan()["index"]["name"].AsString.Should().Be("whole");
            Ids(query).Should().Equal(1);
        }

        private static BsonDocument Row(int id) => new BsonDocument
        {
            ["_id"] = id, ["name"] = "shared", ["a"] = 5, ["list"] = new BsonArray { 1 }
        };

        private static int[] Ids(ILiteQueryable<BsonDocument> query) =>
            query.ToArray().Select(x => x["_id"].AsInt32).OrderBy(x => x).ToArray();
    }
}
