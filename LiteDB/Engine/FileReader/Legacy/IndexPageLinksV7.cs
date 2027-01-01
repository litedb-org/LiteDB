using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// The links that prove that entries belong to an index page
    /// </summary>
    internal sealed partial class IndexPageRepairV7
    {
        /// <summary>
        /// Rate the links of entries behind a damaged part. If the keys have no order, most of them lead to those in front of it.
        /// </summary>
        private Reading RateLast(List<Entry> entries, params Entry[] rated)
        {
            var indexes = new HashSet<ushort>(entries.Select(x => BitConverter.ToUInt16(_buffer, x.Position)));
            var known = this.ReadEntries(out _).TakeWhile(x => this.IsRight(x) && x.End <= entries[0].Position).Where(x => indexes.Add(BitConverter.ToUInt16(_buffer, x.Position)));

            return this.Rate(known.Concat(entries).ToList(), null, rated);
        }

        /// <summary>
        /// The links of the entries prove that they belong to this page
        /// </summary>
        /// <param name="entries">Entries that can be from another page</param>
        /// <param name="isAll">The page has no others</param>
        private bool IsLinkedHere(List<Entry> entries, bool isAll = false)
        {
            var reading = isAll ? this.Rate(entries, null) : this.RateLast(entries, entries.ToArray());

            if (reading.Confirmed > reading.Broken) return true;
            if (_read == null) return false;

            // all neighbours can be on other pages
            var links = entries.SelectMany(x => new[] { (Entry: x, Link: x.Next), (Entry: x, Link: x.Prev) })
                .Where(x => BitConverter.ToUInt32(_buffer, x.Link) != _pageID && BitConverter.ToUInt32(_buffer, x.Link) != uint.MaxValue)
                .Take(MAX_CHECKS).ToList();

            var confirmed = links.Count(x => this.IsLinkedBack(x.Link, x.Link == x.Entry.Prev, BitConverter.ToUInt16(_buffer, x.Entry.Position)));

            return reading.Confirmed + confirmed > reading.Broken + links.Count - confirmed;
        }

        /// <summary>
        /// The entry of another index page that a link leads to links back to the entry with this index
        /// </summary>
        private bool IsLinkedBack(int link, bool isPrev, ushort index)
        {
            var pageID = BitConverter.ToUInt32(_buffer, link);
            var page = _read(pageID);

            if (page == null || page[4] != PageV7.TYPE_INDEX) return false;

            foreach (var other in new IndexPageRepairV7(page, PageRepairV7.GetEnd(page), _pages, pageID).ReadEntries(out _))
            {
                // the last entry can be damaged, and then even its links can be behind the end of the page
                if (other.Next + ADDRESS_SIZE > page.Length || BitConverter.ToUInt16(page, other.Position) != BitConverter.ToUInt16(_buffer, link + 4)) continue;

                var back = isPrev ? other.Next : other.Prev;

                return BitConverter.ToUInt32(page, back) == _pageID && BitConverter.ToUInt16(page, back + 4) == index;
            }

            return false;
        }

        /// <summary>
        /// Tell if the other entry of a link on the lowest level links back. Returns null if it is on another page,
        /// and the last argument if the page has no such entry.
        /// </summary>
        private bool? IsLinked(Dictionary<ushort, Entry> byIndex, Entry entry, int link, bool isPrev, bool? isMissing = false)
        {
            if (BitConverter.ToUInt32(_buffer, link) != _pageID) return null;
            if (byIndex.TryGetValue(BitConverter.ToUInt16(_buffer, link + 4), out var other) == false) return isMissing;

            var back = isPrev ? other.Next : other.Prev;

            return BitConverter.ToUInt32(_buffer, back) == _pageID && BitConverter.ToUInt16(_buffer, back + 4) == BitConverter.ToUInt16(_buffer, entry.Position);
        }
    }
}
