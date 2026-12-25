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
            rows.Insert(new Model { Id = 1, Vector = target });

            // $.Vector.Values does not exist and matched nothing
            rows.Invoking(x => x.Count(m => m.Vector.Values == target.Values)).Should().Throw<NotSupportedException>();
            rows.Invoking(x => x.Count(m => m.Vector.Values.Length == 2)).Should().Throw<NotSupportedException>();
            rows.Invoking(x => x.Query().Select(m => m.Vector.Values).ToList()).Should().Throw<NotSupportedException>();
            rows.Count(m => m.Vector == target).Should().Be(1);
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
