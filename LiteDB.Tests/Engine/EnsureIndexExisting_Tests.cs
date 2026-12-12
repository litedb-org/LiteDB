using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// An existing index of the requested name and expression satisfies a scalar EnsureIndex only
    /// when it is a scalar index giving the requested guarantee (A1-1-01). The engine decides this
    /// for every overload and for SQL, on writable and read-only databases.
    /// </summary>
    public class EnsureIndexExisting_Tests
    {
        [Fact]
        public void Named_unique_ensure_on_a_non_unique_index_throws_already_exist()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["value"] = 1 });
            rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: false).Should().BeTrue();

            Action named = () => rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: true);
            named.Should().Throw<LiteException>().Where(e => e.ErrorCode == LiteException.INDEX_ALREADY_EXIST && e.Message.Contains("not unique"));
            Action sql = () => db.Execute("CREATE UNIQUE INDEX value ON rows($.value)");
            sql.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);

            // A non-unique request is still satisfied, and nothing changed.
            rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: false).Should().BeFalse();
            db.Execute("CREATE INDEX value ON rows($.value)").Single().AsBoolean.Should().BeFalse();
            db.GetCollection("$indexes").Find(Query.EQ("name", "value")).Single()["unique"].AsBoolean.Should().BeFalse();
        }

        [Fact]
        public void Unique_index_still_satisfies_a_non_unique_named_ensure()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: true).Should().BeTrue();
            rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: false).Should().BeFalse();
            rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: true).Should().BeFalse();
        }

        [Fact]
        public void Read_only_named_unique_ensure_on_a_non_unique_index_throws_already_exist()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1, ["value"] = 1 });
                db.GetCollection("rows").EnsureIndex("value", BsonExpression.Create("$.value"), unique: false).Should().BeTrue();
            }
            using var readOnly = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = true });
            var rows = readOnly.GetCollection("rows");
            rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: false).Should().BeFalse();
            Action named = () => rows.EnsureIndex("value", BsonExpression.Create("$.value"), unique: true);
            named.Should().Throw<LiteException>().Where(e => e.ErrorCode == LiteException.INDEX_ALREADY_EXIST && e.Message.Contains("not unique"));
        }

        [Fact]
        public void Scalar_ensure_on_a_vector_index_of_the_same_name_throws_already_exist()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file.Filename);
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["vec"] = new BsonArray(new BsonValue[] { 1.0f, 0.0f }) });
            LiteCollectionVectorExtensions.EnsureIndex(rows, "vec", BsonExpression.Create("$.vec"), new VectorIndexOptions(2, VectorDistanceMetric.Cosine)).Should().BeTrue();

            Action scalar = () => rows.EnsureIndex("vec", BsonExpression.Create("$.vec"), unique: false);
            scalar.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_ALREADY_EXIST);
            db.GetCollection("$indexes").Find(Query.EQ("name", "vec")).Single()["indexType"].AsInt32.Should().Be(1);
        }
    }
}
