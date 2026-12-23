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
        public void Vector_sorts_between_min_value_and_max_value()
        {
            BsonValue vector = Vector(1f);

            vector.CompareTo(BsonValue.MinValue).Should().Be(1);
            vector.CompareTo(BsonValue.MaxValue).Should().Be(-1);
            BsonValue.MaxValue.CompareTo(vector).Should().Be(1);
        }
    }
}
