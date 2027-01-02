using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Mapper
{
    /// <summary>
    /// The engine computes <c>x.At.Date</c> without a kind. The date part of a captured UTC value must be bound the same way.
    /// </summary>
    public class LinqDateKind_Tests
    {
        private static readonly DateTime _utc = new DateTime(2024, 3, 12, 5, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData(5, false)]
        [InlineData(5, true)]
        [InlineData(-5, false)]
        [InlineData(-5, true)]
        public void Calendar_dates_compare_outside_utc_as_in_5_0_21(int hours, bool utcDate)
        {
            using var zone = new LocalTimeZoneScope(TimeSpan.FromHours(hours));
            using var db = new LiteDatabase(":memory:") { UtcDate = utcDate };
            var events = db.GetCollection<Event>();

            // noon in UTC has the same calendar date in both zones
            for (var day = 0; day < 5; day++)
            {
                var at = new DateTime(2024, 3, 10 + day, 12, 0, 0, DateTimeKind.Utc);
                events.Insert(new Event { Id = day + 1, At = at, Days = new List<Day> { new Day { At = at } } });
            }

            var cutoff = _utc;

            // the second query takes the translation from the cache
            for (var i = 0; i < 2; i++)
            {
                Find(events, x => x.At.Date < cutoff.Date).Should().Equal(1, 2);
                Find(events, x => x.At.Date <= cutoff.Date).Should().Equal(1, 2, 3);
                Find(events, x => x.At.Date == cutoff.Date).Should().Equal(3);
                Find(events, x => x.At.Date != cutoff.Date).Should().Equal(1, 2, 4, 5);
                Find(events, x => x.At.Date > cutoff.Date).Should().Equal(4, 5);
                Find(events, x => x.At.Date >= cutoff.Date).Should().Equal(3, 4, 5);
                Find(events, x => cutoff.Date > x.At.Date).Should().Equal(1, 2);
                Find(events, x => x.At.Date.Equals(cutoff.Date)).Should().Equal(3);
                Find(events, x => x.At.Date < cutoff.Date.AddDays(1)).Should().Equal(1, 2, 3);
                Find(events, x => x.At.Date == cutoff.AddDays(1).Date).Should().Equal(4);
                Find(events, x => x.At.Date.AddDays(1) == cutoff.Date).Should().Equal(2);
                Find(events, x => new DateTime(x.At.Year, x.At.Month, x.At.Day) == cutoff.Date).Should().Equal(3);
                Find(events, x => (DateTime?)x.At.Date == cutoff.Date).Should().Equal(3);
                Find(events, x => new[] { cutoff.Date, cutoff.AddDays(1).Date }.Contains(x.At.Date)).Should().Equal(3, 4);
                Find(events, x => new[] { cutoff.Date }.Any(day => day == x.At.Date)).Should().Equal(3);
                Find(events, x => new[] { cutoff.Date }.Any(day => x.At.Date == day)).Should().Equal(3);
                Find(events, x => new[] { cutoff.Date }.Any(day => day.Equals(x.At.Date))).Should().Equal(3);
                Find(events, x => new[] { cutoff.Date, cutoff.AddDays(1).Date }.All(day => day > x.At.Date)).Should().Equal(1, 2);
                Find(events, x => new[] { cutoff.Date, cutoff.AddDays(1).Date }.Where(day => day > x.At.Date).Count() == 1).Should().Equal(3);
                Find(events, x => x.Id > 0 && new[] { cutoff.Date }.Any(day => day == cutoff.Date)).Should().Equal(1, 2, 3, 4, 5);
                Find(events, x => new[] { cutoff.Date.AddHours(12) }.Any(day => day == x.At)).Should().Equal(3);
                Find(events, x => x.Days.Max(day => day.At.Date) < cutoff.Date).Should().Equal(1, 2);
                Find(events, x => cutoff.Date > x.Days.Min(day => day.At.Date)).Should().Equal(1, 2);
                Find(events, x => x.Days.Select(day => day.At.Date).Max() < cutoff.Date).Should().Equal(1, 2);
                Find(events, x => x.Days.Select(day => day.At.Date).ToArray().First() == cutoff.Date).Should().Equal(3);
                Find(events, x => x.Days.Select(day => day.At.Date).Any(day => day == cutoff.Date)).Should().Equal(3);
                Find(events, x => x.Days.Select(day => day.At.Date).Any(day => day.Equals(cutoff.Date))).Should().Equal(3);
                Find(events, x => x.Days.Select(day => day.At.Date).Any(day => cutoff.Date == day)).Should().Equal(3);
                Find(events, x => x.Days.Select(day => day.At.Date).All(day => day >= cutoff.Date)).Should().Equal(3, 4, 5);
                Find(events, x => x.Days.Select(day => day.At.Date).Where(day => day > cutoff.Date).Count() == 1).Should().Equal(4, 5);
                Find(events, x => x.Days.Select(day => day.At.Date).Contains(cutoff.Date)).Should().Equal(3);
                Find(events, x => x.Days.Select(day => day.At.Date).ToArray().Contains(cutoff.Date)).Should().Equal(3);
                Find(events, x => x.Days.Any(day => day.At.Date == cutoff.Date)).Should().Equal(3);
            }

            events.DeleteMany(x => !new[] { cutoff.Date, cutoff.AddDays(1).Date, cutoff.AddDays(2).Date }.Any(day => day == x.At.Date) && x.Id > 2).Should().Be(0);
            events.DeleteMany(x => x.At.Date < cutoff.Date).Should().Be(2);
            events.FindAll().Select(x => x.Id).Should().Equal(3, 4, 5);
        }

        [Fact]
        public void A_stored_time_compares_with_a_captured_utc_date_by_instant()
        {
            using var zone = new LocalTimeZoneScope(TimeSpan.FromHours(5));
            using var db = new LiteDatabase(":memory:");
            var events = db.GetCollection<Event>();
            var cutoff = _utc;

            events.Insert(new Event { Id = 1, At = _utc.Date.AddMinutes(-1) });
            events.Insert(new Event { Id = 2, At = _utc.Date });

            for (var i = 0; i < 2; i++) Find(events, x => x.At < cutoff.Date).Should().Equal(1);
        }

        [Fact]
        public void Only_a_comparison_with_a_calendar_date_removes_the_kind()
        {
            var mapper = new BsonMapper();
            var cutoff = _utc;
            var date = _utc.Date;

            DateTimeKind Kind(Expression<Func<Event, bool>> predicate) => mapper.GetExpression(predicate).Parameters["p0"].AsDateTime.Kind;

            for (var i = 0; i < 2; i++)
            {
                Kind(x => x.At.Date == cutoff.Date).Should().Be(DateTimeKind.Unspecified);
                Kind(x => x.At == cutoff.Date).Should().Be(DateTimeKind.Utc);
                Kind(x => x.At.Date == cutoff).Should().Be(DateTimeKind.Utc);
                // as in 5.0.21, which bound the variable as it is
                Kind(x => x.At.Date == date).Should().Be(DateTimeKind.Utc);
                Kind(x => x.Days.Any(day => day.At == cutoff.Date)).Should().Be(DateTimeKind.Utc);
                Kind(x => x.Days.Select(day => day.At).Contains(cutoff.Date)).Should().Be(DateTimeKind.Utc);
                Kind(x => x.Days.Select(day => day.At).Any(day => day == cutoff.Date)).Should().Be(DateTimeKind.Utc);
            }

            // the cached translation removes the kind of each new value
            cutoff = _utc.AddDays(3);
            mapper.GetExpression<Event, bool>(x => x.At.Date == cutoff.Date).Parameters["p0"].AsDateTime.Kind.Should().Be(DateTimeKind.Unspecified);
        }

        private static IEnumerable<int> Find(ILiteCollection<Event> events, Expression<Func<Event, bool>> predicate) =>
            events.Find(predicate).Select(x => x.Id).OrderBy(x => x).ToArray();

        public class Event
        {
            public int Id { get; set; }
            public DateTime At { get; set; }
            public List<Day> Days { get; set; }
        }

        public class Day
        {
            public DateTime At { get; set; }
        }
    }
}
