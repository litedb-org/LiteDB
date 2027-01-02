using System;
using System.Globalization;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.QueryTest
{
    /// <summary>
    /// The text of Query.ToSQL runs, and returns what the query itself returns. $open_cursors shows the same text.
    /// WHERE stood behind every other clause, where the parser refuses it.
    /// </summary>
    [Trait("Category", "RegressionSince5021")]
    public class QueryToSql_Tests
    {
        [Fact]
        public void The_text_of_a_filtered_ordered_page_runs()
        {
            var query = new LiteDB.Query { Limit = 3, Offset = 1, ForUpdate = true };
            query.Where.Add("_id > 2");
            query.Where.Add("n < 4");
            query.Includes.Add("$.other");
            query.OrderBy.Add(new QueryOrder("n", LiteDB.Query.Descending));
            query.OrderBy.Add(new QueryOrder("_id", LiteDB.Query.Ascending));
            SameResult(query).Should().HaveCount(3);
        }

        [Fact]
        public void The_text_of_a_filtered_group_runs()
        {
            var query = new LiteDB.Query { Select = "{n: @key, c: COUNT(*)}", GroupBy = "n", Having = "COUNT(*) > 3", Limit = 2, Offset = 1 };
            query.Where.Add("_id > 2");
            query.Where.Add("n > 0");
            SameResult(query).Should().HaveCount(2);
        }

        [Theory]
        [InlineData("")]
        [InlineData("de-DE")] // a decimal comma would add elements to the vector
        public void The_text_of_a_vector_filter_runs_in_every_culture(string culture)
        {
            var before = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            try
            {
                foreach (var filtered in new[] { false, true })
                {
                    var query = new LiteDB.Query { VectorField = "v", VectorTarget = new[] { 1f, 0.5f }, VectorMaxDistance = 0.0125, Limit = 5 };
                    if (filtered) query.Where.Add("_id > 1");
                    query.ToSQL("rows").Should().Contain("VECTOR_SIM($.v, [1,0.5]) <= 0.0125");
                    SameResult(query, compare: false).Should().NotBeEmpty();
                }
            }
            finally { CultureInfo.CurrentCulture = before; }
        }

        [Fact]
        public void Open_cursors_show_a_text_that_runs()
        {
            using var db = Create();
            using var reader = db.Execute("SELECT $ FROM rows WHERE n = 1 ORDER BY _id LIMIT 2");
            reader.Read().Should().BeTrue();
            var sql = db.GetCollection("$open_cursors").FindAll().Select(x => x["sql"].AsString).Single(x => x.Contains("ORDER BY"));
            db.Execute(sql).ToEnumerable().Select(x => x["_id"].AsInt32).Should().Equal(1, 6);
        }

        /// <summary>Run the text, and compare it with the query run by the engine.</summary>
        private static string[] SameResult(LiteDB.Query query, bool compare = true)
        {
            using var db = Create();
            var rows = db.Execute(query.ToSQL("rows")).ToEnumerable().Select(x => x.ToString()).ToArray();
            if (compare)
            {
                using var engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream() });
                engine.Insert("rows", Enumerable.Range(0, 30).Select(Row), BsonAutoId.Int32);
                rows.Should().Equal(engine.Query("rows", query).ToEnumerable().Select(x => x.ToString()));
            }
            return rows;
        }

        private static LiteDatabase Create()
        {
            var db = new LiteDatabase(new MemoryStream());
            db.GetCollection("rows").Insert(Enumerable.Range(0, 30).Select(Row));
            return db;
        }

        private static BsonDocument Row(int id) => new BsonDocument
        {
            ["_id"] = id, ["n"] = id % 5, ["v"] = new BsonVector(new[] { 1f, id / 10f }),
            ["other"] = new BsonDocument { ["$id"] = 1, ["$ref"] = "rows" }
        };
    }
}
