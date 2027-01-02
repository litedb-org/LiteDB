using System;
using System.Linq;
using System.Reflection;
using Xunit;

namespace LiteDB.Tests
{
    [CollectionDefinition(Collection, DisableParallelization = true)]
    public sealed class LocalZoneCollection
    {
        public const string Collection = "LocalZone";
    }

    /// <summary>
    /// Replaces the local time zone of this process until it is disposed. Tests that use it belong to
    /// <see cref="LocalZoneCollection"/>. A test in the zone of the machine proves nothing in CI, which runs in UTC.
    /// </summary>
    internal sealed class LocalZone : IDisposable
    {
        public LocalZone(string name)
        {
            var zone = Find(name);

            // .NET has no API for this. TimeZoneInfo.Local returns the cached zone, and so do the DateTime conversions.
            const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
            TimeZoneInfo.ClearCachedData();
            var cache = typeof(TimeZoneInfo).GetFields(any).Single(x => x.Name == "s_cachedData").GetValue(null);
            cache.GetType().GetFields(any).Single(x => x.Name == "_localTimeZone" || x.Name == "m_localTimeZone").SetValue(cache, zone);

            try
            {
                Assert.Same(zone, TimeZoneInfo.Local);
                foreach (var month in Enumerable.Range(1, 12))
                {
                    var utc = new DateTime(2020, month, 15, 12, 0, 0, DateTimeKind.Utc);
                    Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(utc, zone).Ticks, utc.ToLocalTime().Ticks);
                }
            }
            catch
            {
                this.Dispose();
                throw;
            }
        }

        public void Dispose() => TimeZoneInfo.ClearCachedData();

        /// <summary>Find a zone by its IANA name; Windows with NLS and .NET Framework know only their own names.</summary>
        private static TimeZoneInfo Find(string name)
        {
            // TimeZoneInfo.Utc is not what a machine in UTC has: its local dates would get another kind
            if (name == "UTC") return TimeZoneInfo.CreateCustomTimeZone("Local UTC", TimeSpan.Zero, "Local UTC", "Local UTC");

            // Windows has only whole hours also for the first centuries
            if (name == "UTC-5") return TimeZoneInfo.CreateCustomTimeZone(name, TimeSpan.FromHours(-5), name, name);

            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (TimeZoneNotFoundException)
            {
                return TimeZoneInfo.FindSystemTimeZoneById(
                    name == "Europe/Vienna" ? "W. Europe Standard Time" :
                    name == "Europe/Moscow" ? "Russian Standard Time" :
                    name == "America/New_York" ? "Eastern Standard Time" :
                    name == "Australia/Lord_Howe" ? "Lord Howe Standard Time" :
                    name == "Europe/London" ? "GMT Standard Time" :
                    name);
            }
        }
    }
}
