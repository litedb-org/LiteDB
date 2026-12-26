using System;
using System.Globalization;

namespace LiteDB
{
    /// <summary>
    /// Reads dates from text. The result is a local date, and keeps its instant if the text names one.
    /// </summary>
    internal static class DateText
    {
        /// <summary>
        /// Read a date. A text without an offset is UTC if <paramref name="assumeUtc"/> is set, and local time otherwise
        /// </summary>
        public static bool TryParse(string text, IFormatProvider format, bool assumeUtc, out BsonValue value)
        {
            value = null;

            var isDate = DateTime.TryParse(text, format, DateTimeStyles.RoundtripKind, out var date);

            if (!isDate || date.Kind == DateTimeKind.Local)
            {
                // Near both ends of the range, DateTime refuses a text with an offset or reads it a day late. DateTimeOffset
                // reads every instant that exists. If the offset leads out of the range, there is none.
                var isInside = isDate && date.Year > 1 && date.Year < 9999;

                if (isInside && DateTime.TryParse(text, format, DateTimeStyles.AdjustToUniversal, out var utc)) value = FromUtc(utc);
                else if (DateTimeOffset.TryParse(text, format, DateTimeStyles.AssumeUniversal, out var exact)) value = FromUtc(exact.UtcDateTime);
                else if (isDate) value = date;

                return value != null;
            }

            if (date.Kind == DateTimeKind.Unspecified)
            {
                value = assumeUtc ? FromUtc(DateTime.SpecifyKind(date, DateTimeKind.Utc)) : date;
            }
            else
            {
                value = FromUtc(date);
            }

            return true;
        }

        private static BsonValue FromUtc(DateTime utc)
        {
            // DateTime.MinValue and MaxValue are no instants, but text shows them as UTC or as a local time of the writer.
            // Those of another zone than UTC and this one cannot be told from ordinary dates.
            if (utc.Year == 1 && (utc.Truncate() == DateTime.MinValue || utc == DateTime.MinValue.ToUniversalTime())) return DateTime.MinValue;
            if (utc.Year == 9999 && (utc == DateTime.MaxValue || utc == DateTime.MaxValue.ToUniversalTime())) return DateTime.MaxValue;

            return BsonValue.FromStoredDate(utc.Truncate());
        }
    }
}
