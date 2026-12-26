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

        private const string UNFINISHED = "A write of v4 did not finish. The pages behind the last page are copies of the pages before it, ";
        private const string DOUBT = ". Documents can have the content of the unfinished write, or be damaged";

        // each finished write of v4 raises this number in the header by one
        private const int CHANGE_ID_POSITION = 53;

        private const int LAST_PAGE_POSITION = 59;

        private readonly Func<long, byte[]> _read;
        private readonly Func<uint, byte[]> _readPage;

        /// <summary>
        /// A write did not finish
        /// </summary>
        public bool IsInterrupted { get; }

        /// <summary>
        /// Page => place of its original content
        /// </summary>
        public Dictionary<uint, long> Pages { get; } = new Dictionary<uint, long>();

        /// <summary>
        /// What makes it doubtful that all pages have their right content
        /// </summary>
        public List<string> Problems { get; } = new List<string>();

        /// <param name="header">Header page</param>
        /// <param name="filePages">Number of pages in the file</param>
        /// <param name="read">Reads a place of the file as it is. The copies and the header are never encrypted.</param>
        /// <param name="readPage">Reads and decrypts a page at its own place</param>
        public JournalV7(PageV7 header, long filePages, Func<long, byte[]> read, Func<uint, byte[]> readPage)
        {
            _read = read;
            _readPage = readPage;

            var first = (long)header.LastPageID + 1;
            var hasFlag = read(0)[RECOVERY_FLAG_POSITION] != 0;
            var isCopyDamaged = false;

            // the number of the last page can be damaged, but the copies are in order up to the end of the file
            if (first >= filePages)
            {
                first = this.FindStart(filePages, 0);

                if (first < filePages && hasFlag) this.Problems.Add($"The header names {header.LastPageID} as the last page, but the file has {filePages} pages. The copies that v4 makes before it writes were found from page {first} on");
            }

            // before the header is written, it is equal to its copy. If the last pages differ, the wrong one is too low, or that page
            // names another place.
            if (hasFlag == false && first < filePages && this.GetChange(filePages - 1) == 0)
            {
                var copy = BitConverter.ToUInt32(read(filePages - 1), LAST_PAGE_POSITION);

                isCopyDamaged = this.IsLastPage(copy, filePages) == false || (this.IsLastPage(header.LastPageID, filePages) && copy < header.LastPageID);

                if (isCopyDamaged == false) first = (long)copy + 1;
            }

            var ids = new List<long>();

            for (var position = first; position < filePages; position++) ids.Add(this.ReadID(position, hasFlag ? position : first));

            if (hasFlag == false)
            {
                if (ids.All(x => x == NOT_VALID)) return;

                var change = this.GetChange(filePages - 1);

                // the write is finished, and v4 did not get to cut the copies off
                if (change == 1) return;

                // the write before this one is finished, and this one stopped while it made its copies
                if (change < 0 && this.HasFinishedWrite(first, filePages - 1)) return;

                // v4 can overwrite other pages before the header, and then nothing sets the flag. It does not undo that.
                if (change != 0)
                {
                    this.ReportUnclear(ids, first);
                    return;
                }

                first += this.RemoveOlder(ids, first);
            }

            this.IsInterrupted = true;

            var damaged = this.Load(ids, first);

            if (isCopyDamaged) this.Pages.Remove(0);
            else this.ReportNew(ids, first);

            if (damaged.Count > 0)
            {
                this.Problems.Add(UNFINISHED + $"but {damaged.Count} of them cannot be used, at {Join(damaged)}" + DOUBT);
            }
            else if (ids.Count == 0 || ids[ids.Count - 1] != 0)
            {
                this.Problems.Add(UNFINISHED + "but the last ones are missing" + DOUBT);
            }

            if (hasFlag == false)
            {
                var changed = this.Pages.Where(x => this.IsChanged(x.Key, x.Value)).Select(x => x.Key).ToList();

                if (changed.Count > 0) this.Problems.Add($"A write of v4 did not finish, and v4 itself does not notice this one. It was undone: the original content of {changed.Count} page(s) was read from the copies at the end of the file. If an earlier write was interrupted as well, one of these copies can be too old. The pages are {Join(changed)}");
            }
            else if (ids.Count > 0 && ids[0] != NOT_VALID)
            {
                // copies in front of the first one: they are older, or the number of the last page is damaged
                var start = this.FindStart(first, Math.Max(ids[0], 1));
                var skipped = Enumerable.Range(0, (int)(first - start)).Select(x => start + x).Where(x => this.IsChanged((uint)this.ReadID(x, x), x)).ToList();

                if (skipped.Count > 0) this.Problems.Add($"The header names {header.LastPageID} as the last page, but in front of it are {skipped.Count} page(s) that look like copies as well. If this number is damaged, these pages have the content of an unfinished write. They are at {Join(skipped)}");
            }

            var foreign = this.Pages.Keys.Where(x => x > 0 && this.IsForeign(x)).ToList();

            if (foreign.Count > 0) this.Problems.Add($"{foreign.Count} page(s) were read from the copies of an unfinished write, but another page is at their place. That page can have the content of the unfinished write, or be lost: {Join(foreign)}");
        }

        /// <summary>
        /// Without a usable copy of the header nothing tells if the write finished. Then the pages are read as they are.
        /// </summary>
        private void ReportUnclear(List<long> ids, long first)
        {
            this.Load(ids, first);

            var changed = this.Pages.Where(x => x.Key > 0 && this.IsForeign(x.Key) == false && this.IsChanged(x.Key, x.Value)).Select(x => x.Key).ToList();

            this.Pages.Clear();

            if (changed.Count > 0) this.Problems.Add($"Behind the last page are copies that v4 makes before it writes, and nothing tells if that write finished. If not, these pages have the content of an unfinished write: {Join(changed)}");
        }

        /// <summary>
        /// The header that names the new last page was not written, so pages of the new end and older copies can come first. Older
        /// copies end with another header. Returns the number of removed ids.
        /// </summary>
        private int RemoveOlder(List<long> ids, long first)
        {
            var start = ids.Count - 1;
            var header = _read(first + start);

            for (var i = start - 1; i >= 0; i--)
            {
                // the same header can be there twice only if it was written over another copy
                if (ids[i] == 0 && _read(first + i).SequenceEqual(header) == false) break;
                if (ids[i] <= 0) continue;

                // behind the rest of an unfinished journal can be pages that were never written
                if (start - i > 2 && ids[i] <= ids[start]) break;

                start = i;
            }

            ids.RemoveRange(0, start);

            return start;
        }

        /// <summary>
        /// v4 makes no copy of a page that the write adds. If a copy is behind the old last page, one of the two numbers is wrong.
        /// </summary>
        private void ReportNew(List<long> ids, long first)
        {
            if (ids.Count == 0 || ids[ids.Count - 1] != 0) return;

            var last = BitConverter.ToUInt32(_read(first + ids.Count - 1), LAST_PAGE_POSITION);

            // an added page at its own place is no copy
            var added = ids.Where((x, i) => x > last && x != first + i).ToList();

            if (added.Count > 0) this.Problems.Add(UNFINISHED + $"and the copy of the header names {last} as the last page, but there are copies of {Join(added)} as well" + DOUBT);
        }

        /// <summary>
        /// Take the copies that are in order. Returns the places of all others.
        /// </summary>
        private List<long> Load(List<long> ids, long first)
        {
            var exchanged = FindExchanged(ids).ToList();
            var sorted = new HashSet<int>(exchanged.Count > 0 ? Enumerable.Range(0, ids.Count).Where(x => ids[x] != NOT_VALID) : FindSorted(ids));

            foreach (var i in sorted) this.Pages[(uint)ids[i]] = first + i;

            return Enumerable.Range(0, ids.Count).Where(x => sorted.Contains(x) == false).Select(x => first + x).ToList();
        }

        /// <summary>
        /// Two copies were exchanged if all are in order after they are exchanged again. Returns the positions of both. If they are next
        /// to each other, it looks the same as one wrong number.
        /// </summary>
        private static IEnumerable<int> FindExchanged(List<long> ids)
        {
            var valid = Enumerable.Range(0, ids.Count).Where(x => ids[x] != NOT_VALID).ToList();
            var right = valid.Select(x => ids[x]).OrderByDescending(x => x).ToList();
            var wrong = Enumerable.Range(0, valid.Count).Where(x => ids[valid[x]] != right[x]).ToList();

            return wrong.Count == 2 && wrong[1] - wrong[0] > 1 && right.Distinct().Count() == right.Count ? wrong.Select(x => valid[x]) : Enumerable.Empty<int>();
        }

        /// <summary>
        /// There is a header copy of the last finished write
        /// </summary>
        private bool HasFinishedWrite(long first, long end)
        {
            for (var place = end; place >= first; place--)
            {
                if (this.GetChange(place) == 1) return true;
            }

            return false;
        }

        /// <summary>
        /// Go back from a place while the pages in front of it are copies in order
        /// </summary>
        private long FindStart(long place, long id)
        {
            for (; place > 2; place--)
            {
                var previous = this.ReadID(place - 1, place - 1);

                if (previous < id || (previous == id && id > 0)) break;

                id = Math.Max(previous, 1);
            }

            return place;
        }

        /// <summary>
        /// Get the difference between the number of writes in the header and in its copy, or -1 if there is no copy
        /// </summary>
        private int GetChange(long position)
        {
            if (this.ReadID(position, position) != 0) return -1;

            return unchecked((ushort)(BitConverter.ToUInt16(_read(0), CHANGE_ID_POSITION) - BitConverter.ToUInt16(_read(position), CHANGE_ID_POSITION)));
        }

        private bool IsChanged(uint pageID, long place) => _readPage(pageID).SequenceEqual(_read(place)) == false;

        private bool IsLastPage(uint pageID, long filePages) => pageID > 1 && pageID < filePages && this.IsForeign(pageID) == false;

        private bool IsForeign(uint pageID)
        {
            var content = _readPage(pageID);

            return BitConverter.ToUInt32(content, 0) != pageID && content.IsFullZero() == false;
        }

        private static string Join<T>(List<T> places) => string.Join(", ", places.Take(MAX_PLACES)) + (places.Count > MAX_PLACES ? " and others" : "");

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
