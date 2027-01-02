using System;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// When clocks go back, a local hour happens twice. .NET tells the two apart only by a hidden mark in the DateTime.
    /// </summary>
    [Collection(LocalZoneCollection.Collection)]
    public class GeneratedReadRepeatedHour_Tests
    {
        [Theory]
        [InlineData(CompactStorageMode.Legacy)]
        [InlineData(CompactStorageMode.Compact)]
        public void Local_dates_keep_their_instant(CompactStorageMode mode)
        {
            using (new LocalZone("Europe/Vienna"))
            using (var db = GeneratedRead_Tests.Open(mode, direct: true))
            {
                var first = new DateTime(2024, 10, 27, 0, 30, 0, DateTimeKind.Utc);
                var dates = new[] { first, first.AddHours(1) }; // both are 02:30 in Vienna
                var records = db.GetGeneratedCollection<ReadRecord>("records");
                for (var i = 0; i < dates.Length; i++)
                {
                    var record = ReadRecord.Create(i + 1);
                    record.When = dates[i];
                    records.Insert(record);
                }

                records.FindAll().Select(x => x.When.ToUniversalTime()).Should().Equal(dates);
                records.Find("Flag = true").Single().When.ToUniversalTime().Should().Be(dates[1]);
                records.FindById(1).When.ToUniversalTime().Should().Be(dates[0]);
            }
        }
    }
}
