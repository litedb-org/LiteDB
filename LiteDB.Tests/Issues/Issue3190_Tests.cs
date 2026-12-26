using System;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// An ordinary index stored a BsonVector key that the index page reader could not decode.
    /// </summary>
    public class Issue3190_Tests
    {
        private static BsonVector Vector(params float[] values) => new BsonVector(values);

        private static BsonDocument Row(int id, BsonValue value) => new BsonDocument { ["_id"] = id, ["Vec"] = value };

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Collection_stays_usable_when_an_ordinary_index_holds_a_vector(bool indexFirst)
        {
            using var file = new TempFile();

            using (var db = new LiteDatabase(file.Filename))
            {
                var docs = db.GetCollection("docs");

                if (indexFirst) docs.EnsureIndex("ix", "$.Vec");
                docs.Insert(Row(1, Vector(1f, 2f)));
                docs.Insert(Row(2, Vector(3f, 4f)));
                if (!indexFirst) docs.EnsureIndex("ix", "$.Vec");
            }

            using (var db = new LiteDatabase(file.Filename))
            {
                var docs = db.GetCollection("docs");

                docs.Query().Where("$.Vec = @0", Vector(3f, 4f)).GetPlan()["index"]["name"].AsString.Should().Be("ix");
                docs.FindOne("$.Vec = @0", Vector(3f, 4f))["_id"].AsInt32.Should().Be(2);

                docs.Insert(Row(3, Vector(2f, 2f))).AsInt32.Should().Be(3);
                docs.Update(Row(1, Vector(5f, 6f))).Should().BeTrue();
                docs.Delete(2).Should().BeTrue();

                docs.Query().OrderBy("$.Vec").ToArray().Select(x => x["_id"].AsInt32).Should().Equal(3, 1);
                docs.DropIndex("ix").Should().BeTrue();
                docs.Count().Should().Be(2);
            }
        }

        [Theory]
        [InlineData("$.Vec > 5", Query.Ascending)]
        [InlineData("$.Vec > 5", Query.Descending)]
        [InlineData("$.Vec >= 5", Query.Ascending)]
        [InlineData("$.Vec < 5", Query.Ascending)]
        [InlineData("$.Vec > @0", Query.Ascending)]
        [InlineData("$.Vec >= @0", Query.Descending)]
        [InlineData("$.Vec < @0", Query.Ascending)]
        [InlineData("$.Vec < @1", Query.Ascending)]
        [InlineData("$.Vec >= @1", Query.Ascending)]
        public void Range_query_returns_the_same_rows_with_and_without_the_index(string predicate, int order)
        {
            using var db = new LiteDatabase(":memory:");
            var docs = db.GetCollection("docs");

            docs.Insert(Row(1, 1));
            docs.Insert(Row(2, 10));
            docs.Insert(Row(3, "text"));
            docs.Insert(Row(4, Vector(1f, 2f)));
            docs.Insert(Row(5, Vector(3f, 4f)));

            int[] Ids() => docs.Query()
                .Where(predicate, Vector(1f, 2f), BsonValue.MaxValue)
                .OrderBy("$.Vec", order)
                .ToArray()
                .Select(x => x["_id"].AsInt32)
                .ToArray();

            var expected = Ids();

            docs.EnsureIndex("ix", "$.Vec");

            Ids().Should().Equal(expected);
        }

        [Fact]
        public void Stored_max_value_is_greater_than_a_vector_without_an_index()
        {
            using var db = new LiteDatabase(":memory:");
            var docs = db.GetCollection("docs");
            docs.Insert(Row(1, BsonValue.MaxValue));

            docs.Count("$.Vec > @0", Vector(1f)).Should().Be(1);
            docs.Count("$.Vec < @0", Vector(1f)).Should().Be(0);
        }

        [Fact]
        public void Vector_sorts_between_min_value_and_max_value()
        {
            BsonValue vector = Vector(1f);

            vector.CompareTo(BsonValue.MinValue).Should().Be(1);
            vector.CompareTo(BsonValue.MaxValue).Should().Be(-1);
            BsonValue.MaxValue.CompareTo(vector).Should().Be(1);
        }

        [Fact]
        public void Nested_vector_keeps_the_stored_index_order_above_max_value()
        {
            // Existing indexes hold document and array keys in this order.
            BsonValue vector = Vector(1f);

            foreach (var wrap in new Func<BsonValue, BsonValue>[]
            {
                x => new BsonDocument { ["v"] = x },
                x => new BsonArray(x),
                x => new BsonDocument { ["v"] = new BsonArray(x) }
            })
            {
                wrap(BsonValue.MaxValue).CompareTo(wrap(vector)).Should().Be(-1);
                wrap(vector).CompareTo(wrap(BsonValue.MaxValue)).Should().Be(1);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Vector_keys_written_by_a_prerelease_stay_usable(bool rebuild)
        {
            // Written by 6.0.0-prerelease.355, see tools/VectorKeysFixture.
            using var file = new TempFile();
            using (var archive = ZipFile.OpenRead(ArtifactFixtures.Path("VectorKeys_6_0_0_prerelease_355.zip")))
            {
                archive.GetEntry("keys.db").ExtractToFile(file.Filename);
            }

            using var db = new LiteDatabase(file.Filename);
            if (rebuild) db.Rebuild();

            var ids = db.GetCollection("ids");
            ids.FindById(Vector(1f, 2f))["n"].AsInt32.Should().Be(6);
            ids.Insert(new BsonDocument { ["_id"] = Vector(1f, 1f), ["n"] = 7 });
            ids.Insert(new BsonDocument { ["_id"] = 9, ["n"] = 8 });
            ids.FindAll().Select(x => x["n"].AsInt32).Should().Equal(1, 2, 3, 4, 5, 8, 7, 6);

            var top = db.GetCollection("top");
            top.Insert(Row(100, Vector(1f, 3f)));
            top.Insert(Row(101, Vector(1f)));
            CompareWithScan(top, Vector(1f, 2f));

            var nested = db.GetCollection("nested");
            nested.Count().Should().Be(60);
            var values = nested.FindAll().Select(x => x["Vec"]).ToArray();
            CompareWithScan(nested, values);
            for (var i = 0; i < values.Length; i++) nested.Insert(Row(1_000 + i, values[i]));
            nested.DeleteMany("$._id % 3 = 0").Should().BeGreaterThan(0);
            CompareWithScan(nested, values);
        }

        // The same queries through the index and through an expression that no index covers.
        private static void CompareWithScan(ILiteCollection<BsonDocument> rows, params BsonValue[] values)
        {
            foreach (var value in values)
            {
                foreach (var operation in new[] { "=", "<", ">=", ">" })
                {
                    var indexed = rows.Query().Where($"$.Vec {operation} @0", value);
                    indexed.GetPlan()["index"]["name"].AsString.Should().Be("ix");
                    indexed.ToArray().Select(x => x["_id"].AsInt32).Should()
                        .BeEquivalentTo(rows.Query().Where($"FIRST([$.Vec]) {operation} @0", value).ToArray().Select(x => x["_id"].AsInt32));
                }
            }
        }

        [Theory]
        [InlineData(2, true)]
        [InlineData(0, false)]
        [InlineData(1, false)]
        [InlineData(3, false)]
        [InlineData(ushort.MaxValue, false)]
        public void Vector_key_whose_length_does_not_match_its_node_is_reported_as_damage(int storedLength, bool valid)
        {
            // The key node sits inside a larger page buffer.
            var key = new BufferSlice(new byte[8192], 100, 11);
            key.WriteIndexKey(Vector(1f, 2f), 0);
            key.Write((ushort)storedLength, 1);

            Func<BsonValue> read = () => key.ReadIndexKey(0);

            if (valid) read().Should().Be(Vector(1f, 2f));
            else read.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE);
        }
    }
}
