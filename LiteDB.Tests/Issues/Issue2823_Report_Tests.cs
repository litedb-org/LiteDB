using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// What the report of an upgrade says about copies that this version cannot read as they were
    /// </summary>
    [Collection(nameof(Issue2823_Tests))]
    public class Issue2823_Report_Tests
    {
        [Theory]
        [InlineData(1, 1, 10, 11)]
        [InlineData(1, 1, 10, 10)]
        [InlineData("a", "A", 10, 11)]
        public void Copy_that_lost_a_field_is_reported_with_its_original_bytes(object keptId, object id, int keptValue, int value)
        {
            var copy = Entry(new BsonValue(id), value);
            var builder = new V7Builder();
            builder.Add("rows", Entry(new BsonValue(keptId), keptValue), copy);

            var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

            result["rows"].Should().ContainSingle().Which["_id"].Should().Be(new BsonValue(keptId));

            var row = result["_rebuild_errors"].Single(x => x["message"].AsString.StartsWith("Duplicate _id"));
            row["document"].AsBinary.Should().Equal(copy.Document);
            row.ContainsKey("part").Should().BeFalse();
            row["message"].AsString.Should().Contain("other content").And.Contain("names differ only in case (`Name`)");
        }

        [Fact]
        public void Each_kept_document_is_read_once()
        {
            var reader = new Issue2823_Rebuild_Tests.FakeReader();
            var docs = Enumerable.Range(0, 5000).Select(i => new BsonDocument { ["_id"] = i % 2 == 0 ? "A" : "B", ["n"] = i }).ToList();
            docs.InsertRange(0, new[] { "a", "b" }.Select(x => new BsonDocument { ["_id"] = x, ["data"] = new BsonArray(Enumerable.Range(0, 200_000).Select(i => new BsonValue(i))) }));
            reader.Collections["rows"] = docs;

            var watch = Stopwatch.StartNew();
            Issue2823_Rebuild_Tests.Rebuild(reader, db => db.GetCollection("_rebuild_errors").Count().Should().Be(5000));

            // 3 s, and more than two minutes if each copy reads one of them again
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
        }

        private static V7Builder.Entry Entry(BsonValue id, int value)
        {
            var bytes = BsonSerializer.Serialize(new BsonDocument { ["_id"] = id, ["name"] = value, ["Nbme"] = 20 });
            Encoding.ASCII.GetBytes("Name").CopyTo(bytes, Encoding.ASCII.GetString(bytes).IndexOf("Nbme", StringComparison.Ordinal));
            return new V7Builder.Entry { Key = id, Document = bytes };
        }
    }
}
