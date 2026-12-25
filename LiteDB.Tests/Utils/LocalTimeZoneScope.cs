using System;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using FluentAssertions;

namespace LiteDB.Tests
{
    /// <summary>
    /// Gives this process another local time zone. CI runs in UTC, where mistakes with the kind of a date do not show.
    /// Tests do not run in parallel, see xunit.runner.json.
    /// </summary>
    internal sealed class LocalTimeZoneScope : IDisposable
    {
        private readonly string _previous = Environment.GetEnvironmentVariable("TZ");

        internal LocalTimeZoneScope(TimeSpan offset)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Windows has one zone for all processes, so only the cached one of this process can change.
                // The names are s_cachedData and _localTimeZone, on .NET Framework m_localTimeZone.
                var zone = TimeZoneInfo.CreateCustomTimeZone("LiteDB test zone", offset, "LiteDB test zone", "LiteDB test zone");

                TimeZoneInfo.ClearCachedData();

                var cache = typeof(TimeZoneInfo).GetField("s_cachedData", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
                cache.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                    .Single(x => x.FieldType == typeof(TimeZoneInfo) && x.Name.EndsWith("localTimeZone", StringComparison.Ordinal))
                    .SetValue(cache, zone);
            }
            else
            {
                // the sign of Etc/GMT is reversed: Etc/GMT-5 is five hours ahead of UTC
                Environment.SetEnvironmentVariable("TZ", $"Etc/GMT{(offset > TimeSpan.Zero ? "-" : "+")}{Math.Abs(offset.Hours)}");
                TimeZoneInfo.ClearCachedData();
            }

            new DateTime(2024, 3, 12, 12, 0, 0, DateTimeKind.Unspecified).ToUniversalTime()
                .Should().Be(new DateTime(2024, 3, 12, 12, 0, 0, DateTimeKind.Utc) - offset, "the time zone of the test must be active");
        }

        public void Dispose()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) Environment.SetEnvironmentVariable("TZ", _previous);

            TimeZoneInfo.ClearCachedData();
        }
    }
}
