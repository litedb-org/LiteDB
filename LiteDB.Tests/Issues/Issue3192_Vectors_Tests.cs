using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Vector;
using Xunit;

namespace LiteDB.Tests.Issues
{
    // Vector searches and vector indexes on computed vectors.
    public partial class Issue3192_Tests
    {
        [Fact]
        public void A_vector_search_reads_the_expression_it_was_given()
        {
            const string implicitText = "IIF($.Tags ALL > 1, $.v, [0, 1])";
            const string explicitText = "IIF($.Tags[*] ALL > 1, $.v, [0, 1])";
            foreach (var indexed in new[] { false, true })
            {
                using var db = new LiteDatabase(":memory:");
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["Tags"] = 0, ["v"] = new BsonVector(new[] { 1f, 0f }) });
                rows.Insert(new BsonDocument { ["_id"] = 2, ["Tags"] = 5, ["v"] = new BsonVector(new[] { 0.9f, 0.1f }) });
                if (indexed)
                {
                    rows.EnsureIndex("implicit", implicitText, new VectorIndexOptions(2)).Should().BeTrue();
                    rows.EnsureIndex("explicit", explicitText, new VectorIndexOptions(2)).Should().BeTrue();
                    rows.EnsureIndex("implicit", implicitText, new VectorIndexOptions(2)).Should().BeFalse();
                    foreach (var (text, name) in new[] { (implicitText, "implicit"), (explicitText, "explicit") })
                    {
                        var plan = rows.Query().TopKNear(BsonExpression.Create(text), new[] { 1f, 0f }, 1).GetPlan();
                        plan["index"]["name"].AsString.Should().Be(name);
                        plan.ContainsKey("orderBy").Should().BeFalse("the index gives the order");
                    }
                }

                foreach (var (text, ids) in new[] { (implicitText, new[] { 2 }), (explicitText, new[] { 1, 2 }) })
                {
                    var near = rows.Query().WhereNear(BsonExpression.Create(text), new[] { 1f, 0f }, 0.5);
                    if (indexed) IndexOf(near).Should().Be(text == implicitText ? "implicit" : "explicit");
                    near.ToEnumerable().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(ids, text);
                    rows.Query().TopKNear(BsonExpression.Create(text), new[] { 1f, 0f }, 1).ToEnumerable()
                        .Select(x => x["_id"].AsInt32).Should().Equal(ids[0]);
                }
                rows.Query().WhereNear(BsonExpression.Create(implicitText), new[] { 1f, 0f }, 0.5)
                    .TopKNear(BsonExpression.Create(implicitText), new[] { 1f, 0f }, 1).ToEnumerable().Should().ContainSingle();
                Action mixed = () => rows.Query().WhereNear(BsonExpression.Create(implicitText), new[] { 1f, 0f }, 0.5)
                    .TopKNear(BsonExpression.Create(explicitText), new[] { 1f, 0f }, 1);
                mixed.Should().Throw<InvalidOperationException>();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_vector_index_on_the_other_form_gives_its_metric(bool implicitIndex)
        {
            const string text = "ARRAY(MAP($.v => @ * 2))";
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.InsertBulk(Enumerable.Range(1, 9).Select(i => new BsonDocument { ["_id"] = i, ["v"] = new BsonArray { i, 1 } }));
            var options = new VectorIndexOptions(2, VectorDistanceMetric.Euclidean);
            var stored = BsonExpression.Create(text).Source;
            var (indexed, queried) = implicitIndex ? (text, stored) : (stored, text);
            rows.EnsureIndex(indexed, options).Should().BeTrue();
            rows.EnsureIndex(queried, options).Should().BeFalse("it counts as the index on both forms");

            // Cosine distance, which a query without an index measures, puts other rows first and all within the limit.
            var near = rows.Query().WhereNear(BsonExpression.Create(queried), new[] { 6f, 2f }, 2.1);
            near.GetPlan()["index"]["mode"].AsString.Should().Be("VECTOR EXACT SCAN (INDEX ON OTHER FORM)");
            rows.Query().WhereNear(BsonExpression.Create(indexed), new[] { 6f, 2f }, 2.1).GetPlan()["index"]["mode"].AsString.Should().Be("VECTOR INDEX SEARCH");
            near.ToEnumerable().Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 2, 3, 4 });
            rows.Query().TopKNear(BsonExpression.Create(queried), new[] { 6f, 2f }, 1).ToEnumerable().Single()["_id"].AsInt32.Should().Be(3);

            foreach (var form in new[] { text, stored })
            {
                var scored = rows.Query().TopKNearWithScore(BsonExpression.Create(form), new[] { 6f, 2f }, 2).ToArray();
                scored.Select(x => x.Score).Should().Equal(0, 2);
                scored.Should().OnlyContain(x => x.Metric == VectorDistanceMetric.Euclidean);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_vector_index_on_the_other_form_does_not_give_its_vectors(bool implicitIndex)
        {
            const string implicitText = "IIF($.Tags ALL > 1, $.v, $.w)";
            const string explicitText = "IIF($.Tags[*] ALL > 1, $.v, $.w)";
            using var db = new LiteDatabase(":memory:");
            var rows = db.GetCollection("rows");
            rows.Insert(new BsonDocument { ["_id"] = 1, ["Tags"] = 0, ["v"] = new BsonArray { 1, 0 }, ["w"] = new BsonArray { 0, 1 } });
            rows.Insert(new BsonDocument { ["_id"] = 2, ["Tags"] = new BsonArray { 0 }, ["v"] = new BsonArray { 0, 1 }, ["w"] = new BsonArray { 1, 1 } });
            rows.EnsureIndex("one", implicitIndex ? implicitText : explicitText, new VectorIndexOptions(2)).Should().BeTrue();

            foreach (var (text, order) in new[] { (implicitText, new[] { 2, 1 }), (explicitText, new[] { 1, 2 }) })
            {
                var near = rows.Query().TopKNear(BsonExpression.Create(text), new[] { 1f, 0f }, 2);
                near.ToEnumerable().Select(x => x["_id"].AsInt32).Should().Equal(order);
                rows.Query().TopKNear(BsonExpression.Create(text), new[] { 1f, 0f }, 1).ToEnumerable().Single()["_id"].AsInt32.Should().Be(order[0]);
                rows.Query().WhereNear(BsonExpression.Create(text), new[] { 1f, 0f }, 0.1).Count().Should().Be(order[0] == 1 ? 1 : 0);
            }
        }

        [Fact]
        public void Ensuring_a_vector_index_finds_the_one_on_its_form_first()
        {
            const string implicitText = "ARRAY(MAP($.v => @ * 2))";
            const string explicitText = "ARRAY(MAP($.v[*] => @ * 2))";
            using var file = new TempFile();
            var euclidean = new VectorIndexOptions(2, VectorDistanceMetric.Euclidean);
            var cosine = new VectorIndexOptions(2);
            using (var db = new LiteDatabase(file.Filename))
            {
                var rows = db.GetCollection("rows");
                rows.Insert(new BsonDocument { ["_id"] = 1, ["v"] = new BsonArray { 1, 2 } });
                rows.EnsureIndex("a", implicitText, euclidean).Should().BeTrue();
                rows.EnsureIndex(explicitText, euclidean).Should().BeFalse("it counts as the index on both forms");

                // Another casing of the field is the same field, on either form.
                var plan = rows.Query().TopKNear(BsonExpression.Create("ARRAY(MAP($.V[*] => @ * 2))"), new[] { 1f, 0f }, 1).GetPlan();
                plan["index"]["mode"].AsString.Should().Be("VECTOR EXACT SCAN (INDEX ON OTHER FORM)");
                plan["orderBy"].ToString().Should().Contain("$.V[*]");

                rows.EnsureIndex("b", explicitText, cosine).Should().BeTrue();
            }

            using (var db = new LiteDatabase(":memory:"))
            {
                // The index with the generated name comes first, as it did before.
                var rows = db.GetCollection("rows");
                foreach (var start in new[] { true, false })
                {
                    rows.EnsureIndex("a", "$.v", euclidean).Should().Be(start);
                    rows.EnsureIndex("v", "$.v", cosine).Should().Be(start);
                    rows.EnsureIndex("$.v", cosine).Should().BeFalse();
                    rows.EnsureIndex(implicitText, euclidean).Should().Be(start);
                    rows.EnsureIndex(explicitText, euclidean).Should().BeFalse();
                    rows.EnsureIndex("byCosine", explicitText, cosine).Should().Be(start);
                }
            }

            foreach (var readOnly in new[] { false, true })
            {
                using var db = new LiteDatabase(new ConnectionString { Filename = file.Filename, ReadOnly = readOnly });
                var rows = db.GetCollection("rows");
                rows.EnsureIndex(implicitText, euclidean).Should().BeFalse();
                rows.EnsureIndex(explicitText, cosine).Should().BeFalse();
                rows.EnsureIndex("a", explicitText, euclidean).Should().BeFalse();
            }
        }
    }
}
