using System;
using System.Collections.Generic;

namespace LiteDB
{
    public partial class BsonValue
    {
        /// <summary>
        /// Marks a date that knows its instant, and keeps the milliseconds between it and the local time. It fits into
        /// the space that this class leaves unused; documents and arrays grow by 8 bytes. 0 = the instant is not known
        /// </summary>
        private readonly int _instant;

        private const int KnownInstant = 1 << 30;

        /// <summary>
        /// A date from an index key, without the cut to milliseconds. Only DateTime.MaxValue has smaller ticks. Before
        /// revision 3 its key east of UTC was an earlier time, which only these ticks tell from an ordinary date.
        /// </summary>
        internal static BsonValue FromDecodedDateTime(DateTime value) => new BsonValue(BsonType.DateTime, value);

        /// <summary>
        /// A stored date as the local time that is read without UtcDate. Local time cannot name every instant: zones
        /// repeat hours, and dates near both ends of the range do not fit. So the value also keeps the instant, and is
        /// compared, hashed, indexed and written by it. Only its DateTime, and what is computed from that, is local.
        /// The instant must have whole milliseconds.
        /// </summary>
        internal static BsonValue FromStoredDate(DateTime utc) => new BsonValue(utc.ToLocalTime(), utc);

        private BsonValue(DateTime local, DateTime utc)
            : this(BsonType.DateTime, (object)local)
        {
            _instant = KnownInstant + (int)(WholeMilliseconds(local) - WholeMilliseconds(utc));
        }

        // local time can be DateTime.MaxValue, which has smaller ticks
        private static long WholeMilliseconds(DateTime date) => date.Ticks / TimeSpan.TicksPerMillisecond;

        /// <summary>
        /// This date knows its exact instant, whatever its local time says
        /// </summary>
        internal bool IsStoredLocalDate => _instant != 0;

        /// <summary>
        /// The instant by which this date is compared and indexed
        /// </summary>
        internal DateTime UtcInstant
        {
            get
            {
                var date = this.AsDateTime;

                return _instant != 0 ? this.GetInstant(date) : ToInstant(date);
            }
        }

        /// <summary>
        /// The instant by which a date is compared that knows nothing but its DateTime
        /// </summary>
        internal static DateTime ToInstant(DateTime date)
        {
            // Min/max values mean "no date". They are the ends of the range in every zone, whatever their kind.
            if (IsMinOrMax(date)) return DateTime.SpecifyKind(date, DateTimeKind.Utc);

            return date.Kind == DateTimeKind.Utc ? date : date.ToUniversalTime();
        }

        /// <summary>
        /// The date to write into a document. Min/max date values are not converted to UTC - #19
        /// </summary>
        internal DateTime StoredUtc
        {
            get
            {
                var date = this.AsDateTime;

                return _instant != 0 ? this.GetInstant(date) : IsMinOrMax(date) ? date : date.ToUniversalTime();
            }
        }

        private DateTime GetInstant(DateTime local) =>
            new DateTime((WholeMilliseconds(local) - (_instant - KnownInstant)) * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);

        private static bool IsMinOrMax(DateTime date) => date == DateTime.MinValue || date == DateTime.MaxValue;

        /// <summary>
        /// This date as local time, without losing the instant if it is known. Min/max values stay what they are.
        /// As in .NET, a date without a kind is taken as UTC here
        /// </summary>
        internal BsonValue ToLocalDate()
        {
            if (_instant != 0) return this;

            var date = this.AsDateTime;

            if (IsMinOrMax(date)) return DateTime.SpecifyKind(date, DateTimeKind.Local);

            return date.Kind == DateTimeKind.Utc ? FromStoredDate(date) : date.ToLocalTime();
        }

        /// <summary>
        /// This value with every date as it will be read from the file without UtcDate
        /// </summary>
        internal BsonValue WithStoredDates()
        {
            if (this.IsDateTime)
            {
                if (_instant != 0) return this;

                var utc = this.StoredUtc;

                if (utc == DateTime.MinValue) return DateTime.MinValue;
                if (utc == DateTime.MaxValue) return DateTime.MaxValue;

                return FromStoredDate(utc);
            }

            // older versions stored documents of any depth, which can be read again without recursion
            if ((this.IsDocument || this.IsArray) && !NestingGuard.HasStack())
            {
                return BsonSerializer.DeserializeStored(BsonSerializer.Serialize(new BsonDocument { ["v"] = this }))["v"];
            }

            if (this.IsDocument)
            {
                BsonDocument copy = null;
                foreach (var item in this.AsDocument)
                {
                    var value = item.Value.WithStoredDates();
                    if (ReferenceEquals(value, item.Value)) continue;
                    if (copy == null) copy = new BsonDocument(new Dictionary<string, BsonValue>(this.AsDocument.RawValue, StringComparer.OrdinalIgnoreCase), true);
                    copy[item.Key] = value;
                }
                return copy ?? this;
            }

            if (this.IsArray)
            {
                BsonArray copy = null;
                for (var i = 0; i < this.AsArray.Count; i++)
                {
                    var value = this.AsArray[i].WithStoredDates();
                    if (ReferenceEquals(value, this.AsArray[i])) continue;
                    if (copy == null) copy = new BsonArray(this.AsArray);
                    copy[i] = value;
                }
                return copy ?? this;
            }

            return this;
        }
    }
}
