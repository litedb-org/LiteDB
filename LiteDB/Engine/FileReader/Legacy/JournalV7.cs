using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// The original pages that v4 copies behind the last page before it overwrites them. The copies are sorted by page, from the
    /// last one down to the header. If the write did not finish, they are read instead of the pages.
    /// </summary>
    internal sealed class JournalV7
    {
        // v4 sets the last byte of the header while it overwrites pages in place
        private const int RECOVERY_FLAG_POSITION = PageV7.PAGE_SIZE - 1;

        // number of damaged copies that a report names
        private const int MAX_PLACES = 100;

        // the copy has no valid page id
        private const long NOT_VALID = -1;

        private readonly long _filePages;
        private readonly Func<long, byte[]> _read;

        /// <summary>
        /// A write did not finish
        /// </summary>
        public bool IsInterrupted { get; }

        /// <summary>
        /// Page => place of its original content
        /// </summary>
        public Dictionary<uint, long> Pages { get; } = new Dictionary<uint, long>();

        /// <summary>
        /// What is wrong with the copies, or null
        /// </summary>
        public string Damage { get; }

        public JournalV7(PageV7 header, long filePages, Func<long, byte[]> read)
        {
            _filePages = filePages;
            _read = read;

            var first = (long)header.LastPageID + 1;
            var current = read(0);
            var hasFlag = current[RECOVERY_FLAG_POSITION] != 0;

            // v4 can overwrite other pages before the header, and then nothing sets the flag. It does not undo that. The copy of
            // the header proves it: each finished write changes the header.
            if (hasFlag == false && (first >= filePages || current.SequenceEqual(read(filePages - 1)) == false)) return;

            this.IsInterrupted = true;

            var ids = new List<long>();

            for (var position = first; position < filePages; position++) ids.Add(this.ReadID(position, hasFlag ? position : first));

            // the header that names the new last page was not written, so pages of the new end and older copies come first
            if (hasFlag == false)
            {
                var start = ids.Count - 1;

                for (var i = start - 1; i >= 0 && ids[i] != 0; i--)
                {
                    if (ids[i] != NOT_VALID) start = i;
                }

                ids.RemoveRange(0, start);
                first += start;
            }

            foreach (var i in FindSorted(ids)) this.Pages[(uint)ids[i]] = first + i;

            var damaged = Enumerable.Range(0, ids.Count).Where(x => ids[x] == NOT_VALID || this.Pages.TryGetValue((uint)ids[x], out var place) == false || place != first + x).Select(x => first + x).ToList();

            if (damaged.Count > 0)
            {
                this.Damage = $"{damaged.Count} of them cannot be used, at {string.Join(", ", damaged.Take(MAX_PLACES))}{(damaged.Count > MAX_PLACES ? " and others" : "")}";
            }
            else if (ids.Count == 0 || ids[ids.Count - 1] != 0)
            {
                this.Damage = "the last ones are missing";
            }
        }

        /// <summary>
        /// Find the longest row of descending ids. A copy that is not part of it has a wrong id. Returns the positions in the list.
        /// </summary>
        private static IEnumerable<int> FindSorted(List<long> ids)
        {
            // length of a row - 1 => position of its last id, which is the highest possible one
            var last = new List<int>();
            var previous = new int[ids.Count];

            for (var i = 0; i < ids.Count; i++)
            {
                if (ids[i] == NOT_VALID) continue;

                var low = 0;
                var high = last.Count;

                while (low < high)
                {
                    var middle = (low + high) / 2;

                    if (ids[last[middle]] > ids[i]) low = middle + 1;
                    else high = middle;
                }

                previous[i] = low == 0 ? -1 : last[low - 1];

                if (low == last.Count) last.Add(i);
                else last[low] = i;
            }

            for (var i = last.Count == 0 ? -1 : last[last.Count - 1]; i >= 0; i = previous[i]) yield return i;
        }

        private long ReadID(long position, long limit)
        {
            var buffer = _read(position);
            var pageID = BitConverter.ToUInt32(buffer, 0);

            // only a real header can replace the header
            if (pageID == 0) return buffer[4] == PageV7.TYPE_HEADER && FileReaderV7.IsVersion(buffer) ? 0 : NOT_VALID;

            return pageID < limit ? pageID : NOT_VALID;
        }
    }
}
