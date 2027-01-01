using System;
using System.Globalization;

namespace LiteDB
{
    /// <summary>Makes dates from text and numbers.</summary>
    internal partial class BsonExpressionMethods
    {
        /// <summary>
        /// Convert values into DATETIME. Returns empty if not possible to convert
        /// </summary>
        public static BsonValue DATETIME(Collation collation, BsonValue value)
        {
            if (value.IsDateTime)
            {
                return value;
            }
            else if(value.IsString)
            {
                if (DateText.TryParse(value.AsString, collation.Culture.DateTimeFormat, false, out var val))
                {
                    return val;
                }
            }

            return BsonValue.Null;
        }

        /// <summary>
        /// Convert values into DATETIME. Returns empty if not possible to convert. Support custom culture info
        /// </summary>
        public static BsonValue DATETIME(BsonValue value, BsonValue culture)
        {
            if (value.IsDateTime)
            {
                return value;
            }
            else if(value.IsString && culture.IsString)
            {
                var c = new CultureInfo(culture.AsString); // en-US

                if (DateText.TryParse(value.AsString, c.DateTimeFormat, false, out var val))
                {
                    return val;
                }
            }

            return BsonValue.Null;
        }

        /// <summary>
        /// Convert values into DATETIME. Returns empty if not possible to convert
        /// </summary>
        public static BsonValue DATETIME_UTC(Collation collation, BsonValue value)
        {
            if (value.IsDateTime)
            {
                return value;
            }
            else if(value.IsString)
            {
                if (DateText.TryParse(value.AsString, collation.Culture.DateTimeFormat, true, out var val))
                {
                    return val;
                }
            }

            return BsonValue.Null;
        }

        /// <summary>
        /// Convert values into DATETIME. Returns empty if not possible to convert
        /// </summary>
        public static BsonValue DATETIME_UTC(BsonValue value, BsonValue culture)
        {
            if (value.IsDateTime)
            {
                return value;
            }
            else if(value.IsString && culture.IsString)
            {
                var c = new CultureInfo(culture.AsString); // en-US

                if (DateText.TryParse(value.AsString, c.DateTimeFormat, true, out var val))
                {
                    return val;
                }
            }

            return BsonValue.Null;
        }

        /// <summary>
        /// Create a new instance of DATETIME based on year, month, day (local time)
        /// </summary>
        public static BsonValue DATETIME(BsonValue year, BsonValue month, BsonValue day)
        {
            if (year.IsNumber && month.IsNumber && day.IsNumber)
            {
                return new DateTime(year.AsInt32, month.AsInt32, day.AsInt32);
            }

            return BsonValue.Null;
        }

        /// <summary>
        /// Create a new instance of DATETIME based on year, month, day (UTC)
        /// </summary>
        public static BsonValue DATETIME_UTC(BsonValue year, BsonValue month, BsonValue day)
        {
            if (year.IsNumber && month.IsNumber && day.IsNumber)
            {
                return new DateTime(year.AsInt32, month.AsInt32, day.AsInt32, 0, 0, 0, DateTimeKind.Utc);
            }

            return BsonValue.Null;
        }
    }
}
