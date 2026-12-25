using System;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Dates in v4 files that are upgraded in time zones other than UTC
    /// </summary>
    [Collection(nameof(Issue2823_Tests))]
    public class Issue2823_Dates_Tests
    {
        [Theory]
        [InlineData("Asia/Tokyo", false)]
        [InlineData("America/Los_Angeles", true)]
        public void Index_is_checked_with_the_dates_that_it_will_read(string name, bool isKept)
        {
            InZone(name, () =>
            {
                // one more day is too late in Tokyo and in UTC, but not in Los Angeles
                var date = new DateTime(9999, 12, 31, isKept ? 4 : 0, 0, 0, DateTimeKind.Utc).AddHours(isKept ? 0 : -4);
                var reader = new Issue2823_Rebuild_Tests.FakeReader();
                reader.Collections["rows"] = new[] { new BsonDocument { ["_id"] = 1, ["d"] = date } };
                reader.Indexes["rows"] = new[] { new IndexInfo { Name = "next", Expression = "DATEADD('day',1,$.d)" } };

                Issue2823_Rebuild_Tests.Rebuild(reader, db =>
                {
                    db.GetCollection("rows").Count().Should().Be(1);
                    db.GetCollection("$indexes").Find("name = 'next'").Any().Should().Be(isKept);
                });
            });
        }

        [Theory]
        [InlineData("Asia/Tokyo")]
        [InlineData("America/Los_Angeles")]
        [InlineData("UTC")]
        public void First_and_last_date_are_equal_to_themselves_in_each_time_zone(string name)
        {
            InZone(name, () =>
            {
                foreach (var date in new[] { DateTime.MinValue, DateTime.MaxValue })
                foreach (var id in new BsonValue[] { date, new BsonDocument { ["d"] = new BsonArray { date } } })
                {
                    var builder = new V7Builder();
                    var docs = new[] { "first", "second" }.Select(x => new BsonDocument { ["_id"] = id, ["name"] = x }).ToArray();
                    builder.Add("rows", docs);

                    var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

                    result["rows"].Should().ContainSingle().Which["name"].AsString.Should().Be("first");
                    result.Messages().Should().ContainSingle().Which.Should().StartWith("Duplicate _id");
                }
            });
        }

        [Theory]
        [InlineData("Asia/Tokyo", true)]
        [InlineData("Asia/Tokyo", false)]
        [InlineData("Europe/Berlin", true)]
        [InlineData("America/Los_Angeles", false)]
        public void Last_date_is_a_duplicate_next_to_another_date_of_its_day(string name, bool isWrittenInUtc)
        {
            InZone(name, () =>
            {
                var builder = new V7Builder();
                builder.Add("rows", new[] { new DateTime(9999, 12, 31, 23, 30, 0, DateTimeKind.Utc), DateTime.MaxValue, DateTime.MaxValue }.Select((x, i) => new V7Builder.Entry
                {
                    Key = x,
                    Document = BsonSerializer.Serialize(new BsonDocument { ["_id"] = x, ["name"] = "r" + i }),
                    DateTicks = isWrittenInUtc && i > 0 ? DateTime.MaxValue.Ticks : 0
                }).ToArray());

                var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

                result["rows"].Select(x => x["name"].AsString).Should().BeEquivalentTo("r0", "r1");
                result.Messages().Should().ContainSingle().Which.Should().StartWith("Duplicate _id");
            });
        }

        [Theory]
        [InlineData("America/New_York")]
        [InlineData("America/Los_Angeles")]
        [InlineData("Asia/Tokyo")]
        public void Arrays_with_the_first_date_do_not_stop_the_upgrade(string name)
        {
            InZone(name, () =>
            {
                // v4 calls these arrays equal
                var early = new DateTime(1, 1, 1, 3, 30, 0, DateTimeKind.Utc);
                var reader = new Issue2823_Rebuild_Tests.FakeReader();
                reader.Collections["rows"] = new[] { early, DateTime.MinValue }.Select(x => new BsonDocument { ["_id"] = new BsonArray { 1, x } }).ToList();

                Issue2823_Rebuild_Tests.Rebuild(reader, db =>
                {
                    var reported = db.GetCollection("_rebuild_errors").Count();
                    (db.GetCollection("rows").Count() + reported).Should().Be(2);
                });
            });
        }

        [Theory]
        [InlineData("America/New_York")]
        [InlineData("Asia/Tokyo")]
        public void Dates_of_the_first_and_last_day_are_no_damage(string name)
        {
            InZone(name, () =>
            {
                var builder = new V7Builder();
                var early = new DateTime(1, 1, 1, 3, 30, 0, DateTimeKind.Utc);
                var late = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc);
                var hour = new DateTime(2020, 11, 1, 5, 30, 0, DateTimeKind.Utc);
                builder.Add("rows", new[] { early, late, hour }.Select((x, i) => new BsonDocument { ["_id"] = new BsonDocument { ["c"] = i, ["to"] = x } }).ToArray());

                var result = Issue2826_Fixture.UpgradeAny(builder.Build().ToArray());

                result["rows"].Should().HaveCount(3);
                result.Messages().Should().BeEmpty();
            });
        }

        [Theory]
        [InlineData("America/Los_Angeles")]
        [InlineData("Asia/Tokyo")]
        public void Damage_in_another_collection_does_not_lose_the_first_and_last_date(string name)
        {
            InZone(name, () =>
            {
                var builder = new V7Builder();
                builder.Add("rows", new BsonDocument { ["_id"] = DateTime.MinValue }, new BsonDocument { ["_id"] = DateTime.MaxValue });
                builder.Add("other", new BsonDocument { ["_id"] = 1 });
                builder.Build();
                Array.Clear(builder[builder.CollectionPage(1)], 0, 4096);

                Issue2826_Fixture.UpgradeAny(builder.ToArray())["rows"].Should().HaveCount(2);
            });
        }

        [Fact]
        public void Report_names_the_right_kept_id_if_a_date_in_it_is_in_the_repeated_hour()
        {
            InZone("Europe/Berlin", () =>
            {
                var first = new DateTime(2020, 10, 25, 0, 30, 0, DateTimeKind.Utc);
                var reader = new Issue2823_Rebuild_Tests.FakeReader();
                reader.Collections["rows"] = new[] { first, first.AddHours(1) }.Select(x => new BsonDocument { ["_id"] = new BsonDocument { ["t"] = x } }).ToList();

                Issue2823_Rebuild_Tests.Rebuild(reader, db =>
                {
                    db.UtcDate = true;
                    var row = db.GetCollection("_rebuild_errors").FindAll().Single();
                    row["keptId"]["t"].AsDateTime.Should().Be(first);
                    row["documentId"]["t"].AsDateTime.Should().Be(first.AddHours(1));
                    row["message"].AsString.Should().Contain("T00:30:00").And.Contain("T01:30:00");
                });
            });
        }

        private static void InZone(string name, Action action)
        {
            var zone = Environment.GetEnvironmentVariable("TZ");

            try
            {
                Environment.SetEnvironmentVariable("TZ", name);
                TimeZoneInfo.ClearCachedData();

                // Windows ignores the variable
                if (TimeZoneInfo.Local.Id == name) action();
            }
            finally
            {
                Environment.SetEnvironmentVariable("TZ", zone);
                TimeZoneInfo.ClearCachedData();
            }
        }
    }
}
