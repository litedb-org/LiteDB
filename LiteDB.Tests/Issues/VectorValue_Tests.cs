using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>Vectors as _id, as members of mapped classes, and without values.</summary>
    public class VectorValue_Tests
    {
        private static BsonVector Vector(params float[] values) => new BsonVector(values);

        [Fact]
        public void Computed_array_index_can_be_ensured_again_with_an_explicit_array()
        {
            using var file = new TempFile();
            using (var db = new LiteDatabase(file.Filename))
            {
                db.GetCollection("rows").EnsureIndex("matches", "$.a = [1.0,2.0]").Should().BeTrue();
            }

            using var reopened = new LiteDatabase(file.Filename);
            var rows = reopened.GetCollection("rows");
            Action ensureVector = () => rows.EnsureIndex("matches", Query.EQ("a", new[] { 1f, 2f }));
            ensureVector.Should().Throw<ArgumentException>().WithMessage("*Parameters*");
            rows.EnsureIndex("matches", Query.EQ("a", new BsonArray { 1.0, 2.0 })).Should().BeFalse();
        }

        [Theory]
        [InlineData(ConnectionType.Direct, null)]
        [InlineData(ConnectionType.Shared, null)]
        [InlineData(ConnectionType.Direct, "secret")]
        public void Collection_with_vector_ids_stays_usable(ConnectionType connection, string password)
        {
            using var file = new TempFile();
            var settings = new ConnectionString { Filename = file, Connection = connection, Password = password };
            var ids = new BsonValue[] { Vector(3f, 4f), 7, Vector(1f, 2f), Vector(), "text", Vector(1f), Vector(Enumerable.Repeat(1f, 255).ToArray()) };
            var sorted = new BsonValue[] { 7, "text", ids[3], ids[5], ids[6], ids[2], ids[0] };

            using (var db = new LiteDatabase(settings))
            {
                var rows = db.GetCollection("rows");
                foreach (var id in ids) rows.Insert(new BsonDocument { ["_id"] = id, ["n"] = 1 }).Should().Be(id);

                rows.Invoking(x => x.Insert(new BsonDocument { ["_id"] = Vector(1f, 2f) }))
                    .Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
            }

            using (var db = new LiteDatabase(settings))
            {
                var rows = db.GetCollection("rows");
                rows.FindAll().Select(x => x["_id"]).Should().Equal(sorted);
                foreach (var id in ids) rows.FindById(id)["_id"].Should().Be(id);
                rows.Max().Should().Be(sorted.Last());
                rows.Min().Should().Be(sorted.First());

                rows.Update(new BsonDocument { ["_id"] = ids[0], ["n"] = 2 }).Should().BeTrue();
                rows.Upsert(new BsonDocument { ["_id"] = ids[2], ["n"] = 2 }).Should().BeFalse();
                rows.Upsert(new BsonDocument { ["_id"] = Vector(9f), ["n"] = 2 }).Should().BeTrue();
                rows.Delete(ids[3]).Should().BeTrue();
                rows.DeleteMany("$.n = 1").Should().Be(4);
            }

            using (var db = new LiteDatabase(settings))
            {
                db.GetCollection("rows").FindAll().Select(x => x["_id"]).Should().Equal(ids[2], ids[0], Vector(9f));
                db.DropCollection("rows").Should().BeTrue();
            }
        }

        [Fact]
        public void Rebuild_keeps_vector_ids()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(file);
            var rows = db.GetCollection("rows");
            for (var i = 0; i < 300; i++) rows.Insert(new BsonDocument { ["_id"] = Vector(i % 7, i), ["n"] = i });

            db.Rebuild();

            db.CollectionExists("_rebuild_errors").Should().BeFalse();
            db.GetCollection("rows").FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(Enumerable.Range(0, 300));
            for (var i = 0; i < 300; i++) db.GetCollection("rows").FindById(Vector(i % 7, i))["n"].AsInt32.Should().Be(i);
        }

        [Fact]
        public void Vector_that_is_too_long_for_an_id_is_refused_and_changes_nothing()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = Vector(1f) });

            rows.Invoking(x => x.Insert(new BsonDocument { ["_id"] = Vector(new float[256]) }))
                .Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_INDEX_KEY);

            rows.Insert(new BsonDocument { ["_id"] = Vector(2f) });
            rows.Count().Should().Be(2);
        }

        public class Model
        {
            public int Id { get; set; }
            public BsonVector Vector { get; set; }
            public List<BsonVector> List { get; set; }
            public BsonVector[] Array { get; set; }
            public Dictionary<string, BsonVector> Map { get; set; }
            public BsonValue Any { get; set; }
            public float[] Raw { get; set; }
        }

        public class VectorId
        {
            public BsonVector Id { get; set; }
            public string Name { get; set; }
        }

        public class Constructed
        {
            public Constructed(int id, BsonVector vector) { this.Id = id; this.Vector = vector; }
            public int Id { get; }
            public BsonVector Vector { get; }
        }

        [Fact]
        public void Mapped_vector_members_can_be_read_back()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Model>("rows");
            rows.Insert(new Model
            {
                Id = 1,
                Vector = Vector(1f, 2f),
                List = new List<BsonVector> { Vector(3f), null, Vector() },
                Array = new[] { Vector(4f) },
                Map = new Dictionary<string, BsonVector> { ["a"] = Vector(5f) },
                Any = Vector(6f),
                Raw = new[] { 7f }
            });
            rows.Insert(new Model { Id = 2 });

            var row = rows.FindById(1);
            row.Vector.Values.Should().Equal(1f, 2f);
            row.List.Should().HaveCount(3);
            row.List[0].Values.Should().Equal(3f);
            row.List[1].Should().BeNull();
            row.List[2].Values.Should().BeEmpty();
            row.Array.Single().Values.Should().Equal(4f);
            row.Map["a"].Values.Should().Equal(5f);
            row.Any.AsVector.Should().Equal(6f);
            row.Raw.Should().Equal(7f);
            rows.FindById(2).Vector.Should().BeNull();

            rows.EnsureIndex(x => x.Vector, new VectorIndexOptions(2));
            rows.Query().TopKNear(x => x.Vector, new[] { 1f, 2f }, 1).ToList().Single().Vector.Values.Should().Equal(1f, 2f);
            rows.Query().Where(x => x.Id == 1).Select(x => x.Vector).Single().Values.Should().Equal(1f, 2f);
            rows.Query().Where(x => x.Id == 1).Select(x => new { x.Vector }).Single().Vector.Values.Should().Equal(1f, 2f);
        }

        [Fact]
        public void Values_of_a_mapped_vector_are_refused_in_expressions()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Model>("rows");
            var target = Vector(1f, 2f);
            var values = target.Values;
            rows.Insert(new Model { Id = 1, Vector = target });

            // $.Vector.Values does not exist and matched nothing
            rows.Invoking(x => x.Count(m => m.Vector.Values == values)).Should().Throw<NotSupportedException>();
            rows.Invoking(x => x.Count(m => m.Vector.Values.Length == 2)).Should().Throw<NotSupportedException>();
            rows.Invoking(x => x.Query().Select(m => m.Vector.Values).ToList()).Should().Throw<NotSupportedException>();
            rows.Count(m => m.Vector == target).Should().Be(1);
        }

        [Fact]
        public void Values_of_a_captured_vector_are_an_array_in_expressions()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection<Model>("rows");
            rows.Insert(new Model { Id = 2, Raw = new[] { 1f, 2f } });
            rows.Insert(new Model { Id = 3, Raw = new[] { 3f, 4f, 5f } });

            // the second and the third use the cached translation of the first
            foreach (var target in new[] { Vector(1f, 2f), Vector(3f, 4f, 5f), Vector(1f, 2f) })
            {
                rows.Query().Where(m => m.Raw == target.Values).Single().Id.Should().Be(target.Values.Length);
                rows.Query().Where(m => m.Id == target.Values.Length).Single().Raw.Should().Equal(target.Values);
                rows.Query().Where(m => m.Id == 2).Select(m => new { m.Id, Values = target.Values }).Single().Values.Should().Equal(target.Values);
            }

            var vectors = new[] { Vector(1f, 2f) };
            rows.Invoking(x => x.Count(m => m.Raw == vectors[DateTime.Now.Year * 0].Values)).Should().Throw<NotSupportedException>(); // as before
        }

        [Fact]
        public void Query_helpers_find_vectors_and_not_arrays()
        {
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            // more digits than the text of a vector shows
            var ids = new[] { Vector(1.00001f, 2f), Vector(1.00002f, 2f), Vector(5f, 6f) };
            for (var i = 0; i < 3; i++) rows.Insert(new BsonDocument { ["_id"] = ids[i], ["n"] = i, ["a"] = new BsonArray { ids[i] }, ["d"] = new BsonDocument { ["v"] = ids[i] } });

            void Check(BsonExpression query, params int[] expected) => rows.Find(query).Select(x => x["n"].AsInt32).Should().BeEquivalentTo(expected, query.Source);

            Check(Query.EQ("_id", ids[1]), 1);
            Check(Query.EQ("d", new BsonDocument { ["v"] = ids[1] }), 1);
            Check(Query.EQ("a", new BsonArray { ids[1] }), 1);
            Check(Query.Not("_id", ids[1]), 0, 2);
            Check(Query.LT("_id", ids[1]), 0);
            Check(Query.LTE("_id", ids[1]), 0, 1);
            Check(Query.GT("_id", ids[1]), 2);
            Check(Query.GTE("_id", ids[1]), 1, 2);
            Check(Query.Between("_id", ids[1], ids[2]), 1, 2);
            Check(Query.Between("_id", 1, ids[1]), 0, 1);
            Check(Query.In("_id", ids[0], ids[2]), 0, 2);
            Check(Query.Any().EQ("a", ids[1]), 1);
            Check(Query.Any().Not("a", ids[1]), 0, 2);
            Check(Query.Any().LT("a", ids[1]), 0);
            Check(Query.Any().LTE("a", ids[1]), 0, 1);
            Check(Query.Any().GT("a", ids[1]), 2);
            Check(Query.Any().GTE("a", ids[1]), 1, 2);
            Check(Query.Any().Between("a", ids[1], ids[2]), 1, 2);
            Check(Query.And(Query.GT("_id", ids[0]), Query.LT("_id", ids[2])), 1);

            rows.Insert(new BsonDocument { ["_id"] = 3, ["n"] = 3, ["a"] = new BsonArray { new BsonArray { ids[1] } }, ["d"] = new BsonDocument { ["v"] = new BsonDocument { ["v"] = ids[1] } } });
            Check(Query.EQ("a", new BsonArray { new BsonArray { ids[1] } }), 3);
            Check(Query.EQ("d", new BsonDocument { ["v"] = new BsonDocument { ["v"] = ids[1] } }), 3);
            rows.Delete(3);

            Query.EQ("x", null).Source.Should().Be("$.x=null");
            Query.EQ("x", new BsonVector(null)).Source.Should().Be("$.x=null");
            Query.In("x", 1, "a").Source.Should().Be("$.x IN [1,\"a\"]");
            rows.DeleteMany(Query.Not("_id", ids[1])).Should().Be(2);
            rows.Count().Should().Be(1);

            // the query keeps the values that it was made with
            var changed = new[] { 1.00002f, 2f };
            var top = Query.EQ("_id", changed);
            var nested = Query.EQ("a", new BsonArray { new BsonVector(changed) });
            changed[0] = 9f;
            Check(top, 1);
            Check(nested, 1);

            // a float[] becomes a vector, while the mapper stores a float[] member as an array
            var models = db.GetCollection<Model>("models");
            models.Insert(new Model { Id = 1, Raw = new[] { 1f, 2f } });
            models.Count(Query.EQ("Raw", new[] { 1f, 2f })).Should().Be(0);
            models.Count(Query.EQ("Raw", new BsonArray { 1.0, 2.0 })).Should().Be(1);
            models.Count(x => x.Raw == new[] { 1f, 2f }).Should().Be(1);
        }

        [Fact]
        public void Query_helpers_refuse_a_value_that_is_nested_too_deeply()
        {
            var value = new BsonArray();
            for (var i = 0; i < 200_000; i++) value = new BsonArray { value };

            FluentActions.Invoking(() => Query.EQ("a", value)).Should().Throw<LiteException>();
        }

        [Fact]
        public void Mapped_vector_ids_and_constructor_arguments_can_be_read_back()
        {
            using var db = new LiteDatabase(":memory:");
            var ids = db.GetCollection<VectorId>("ids");
            ids.Insert(new VectorId { Id = Vector(1f), Name = "a" });
            ids.Insert(new VectorId { Id = Vector(2f), Name = "b" });
            ids.FindById(Vector(2f)).Name.Should().Be("b");
            ids.FindOne(x => x.Name == "a").Id.Values.Should().Equal(1f);

            var rows = db.GetCollection<Constructed>("constructed");
            rows.Insert(new Constructed(1, Vector(3f)));
            rows.FindById(1).Vector.Values.Should().Equal(3f);
        }

        [Fact]
        public void Vector_member_accepts_a_plain_value_and_refuses_another_type()
        {
            var mapper = new BsonMapper();
            mapper.Deserialize<BsonVector>(new BsonValue((object)new[] { 1f })).Values.Should().Equal(1f);
            mapper.Deserialize<BsonVector>(BsonValue.Null).Should().BeNull();

            foreach (var other in new BsonValue[] { 1, "text", new BsonDocument(), new BsonArray { 1.0 } })
            {
                mapper.Invoking(x => x.Deserialize<BsonVector>(other)).Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.MAPPING_ERROR);
            }

            mapper.RegisterType<BsonVector>(x => "custom", x => Vector(9f));
            mapper.Deserialize<BsonVector>("custom").Values.Should().Equal(9f);
        }

        [Fact]
        public void Vector_without_values_is_a_null()
        {
            var vector = new BsonVector(null);
            BsonValue converted = (float[])null;

            foreach (var value in new[] { vector, converted })
            {
                value.IsNull.Should().BeTrue();
                value.IsVector.Should().BeFalse();
                value.Should().Be(BsonValue.Null);
                value.CompareTo(BsonValue.Null).Should().Be(0);
                value.GetHashCode().Should().Be(BsonValue.Null.GetHashCode());
                value.ToString().Should().Be(BsonValue.Null.ToString());
            }

            vector.Values.Should().BeNull();
            vector.Clone().IsNull.Should().BeTrue();
        }

        [Theory]
        [InlineData(CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Auto)]
        public void Vector_without_values_can_be_stored(CompactStorageMode storage)
        {
            using var file = new TempFile();
            using var db = new LiteDatabase(new ConnectionString { Filename = file, CompactStorage = storage });
            var rows = db.GetCollection("rows");
            rows.EnsureIndex("v", "$.v", new VectorIndexOptions(2));
            rows.EnsureIndex("w", "$.w");

            var id = rows.Insert(new BsonDocument { ["v"] = new BsonVector(null), ["w"] = new BsonVector(null), ["a"] = new BsonArray { new BsonVector(null) } });
            rows.Insert(new BsonDocument { ["v"] = Vector(1f, 2f) });
            rows.Invoking(x => x.Insert(new BsonDocument { ["_id"] = new BsonVector(null) })) // as any null
                .Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATA_TYPE);

            var row = rows.FindById(id);
            row["v"].IsNull.Should().BeTrue();
            row["a"][0].IsNull.Should().BeTrue();
            rows.Count("$.w = null").Should().Be(2);
            rows.Count().Should().Be(2);
            rows.Query().TopKNear("$.v", new[] { 1f, 2f }, 5).ToList().Should().ContainSingle();

            var models = db.GetCollection<Model>("models");
            models.Insert(new Model { Id = 1, Vector = new BsonVector(null) });
            models.FindById(1).Vector.Should().BeNull();
        }
    }
}
