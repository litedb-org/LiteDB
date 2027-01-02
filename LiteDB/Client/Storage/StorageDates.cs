using System;

namespace LiteDB
{
    /// <summary>
    /// The upload dates of stored files. Readers and writers recognise the version of a file by its date, so two versions
    /// must never get the same one: not when one replaces the other, and not when the file was deleted in between,
    /// where nothing stored tells the date before. Another process that stores the file again in the same tick of the
    /// clock is not covered.
    /// </summary>
    internal sealed class StorageDates
    {
        /// <summary>
        /// One for all databases of the process, as two of them can have the same file open.
        /// </summary>
        internal static readonly StorageDates Shared = new StorageDates();

        // A date that is further ahead of the clock is not remembered: the clock was set back, or one file has a date in
        // the future, which must not move the dates of all others.
        private static readonly TimeSpan _maxAhead = TimeSpan.FromMinutes(1);

        private readonly object _lock = new object();
        private DateTime _last;

        /// <summary>
        /// The UTC date of the next version, in the milliseconds that the database keeps. A system clock can show the same
        /// time for many milliseconds (about 15 on Windows with .NET Framework).
        /// </summary>
        internal DateTime Next(DateTime? previous, DateTime utcNow)
        {
            var now = utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerMillisecond));

            lock (_lock)
            {
                var next = _last >= now && _last - now < _maxAhead ? _last.AddMilliseconds(1) : now;
                if (previous >= next && previous < DateTime.MaxValue.AddDays(-2)) next = previous.Value.AddMilliseconds(1);
                if (next - now < _maxAhead) _last = next;
                return next;
            }
        }
    }
}
