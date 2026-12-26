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
        public static bool TryParse(string text, IFormatProvider format, bool assumeUtc, out BsonValue value) =>
            TryParse(text, format, assumeUtc, FromOldText, out value);

        /// <summary>
        /// Read the date of a query text, such as Query.EQ writes: always the exact instant, also if an older version
        /// wrote DateTime.MinValue like that
        /// </summary>
        public static bool TryParseLiteral(string text, IFormatProvider format, out BsonValue value) =>
            TryParse(text, format, false, FromUtc, out value);

        private static bool TryParse(string text, IFormatProvider format, bool assumeUtc, Func<DateTime, BsonValue> fromUtc, out BsonValue value)
        {
            value = null;

            var isDate = DateTime.TryParse(text, format, DateTimeStyles.RoundtripKind, out var date);

            if (!isDate || date.Kind == DateTimeKind.Local)
            {
                // Near both ends of the range, DateTime refuses a text with an offset or reads it a day late. DateTimeOffset
                // reads every instant that exists. If the offset leads out of the range, there is none.
                var isInside = isDate && date.Year > 1 && date.Year < 9999;

                if (isInside && DateTime.TryParse(text, format, DateTimeStyles.AdjustToUniversal, out var utc)) value = fromUtc(utc);
                else if (DateTimeOffset.TryParse(text, format, DateTimeStyles.AssumeUniversal, out var exact)) value = fromUtc(exact.UtcDateTime);
                else if (isDate) value = date;

                return value != null;
            }

            if (date.Kind == DateTimeKind.Unspecified)
            {
                value = assumeUtc ? fromUtc(DateTime.SpecifyKind(date, DateTimeKind.Utc)) : date;
            }
            else
            {
                value = fromUtc(date);
            }

            return true;
        }

        // Older versions wrote DateTime.MinValue as a local time of the writer. That of another zone than this one cannot
        // be told from an ordinary date.
        private static BsonValue FromOldText(DateTime utc) =>
            utc.Year == 1 && utc == DateTime.MinValue.ToUniversalTime() ? DateTime.MinValue : FromUtc(utc);

        private static BsonValue FromUtc(DateTime utc)
        {
            // No document can hold the ticks of DateTime.MaxValue, so also its old text names nothing else.
            if (utc.Year == 1 && utc.Truncate() == DateTime.MinValue) return DateTime.MinValue;
            if (utc.Year == 9999 && (utc == DateTime.MaxValue || utc == DateTime.MaxValue.ToUniversalTime())) return DateTime.MaxValue;

            return BsonValue.FromStoredDate(utc.Truncate());
        }
    }
}
