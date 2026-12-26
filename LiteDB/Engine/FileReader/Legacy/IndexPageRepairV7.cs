using System;
using System.Collections.Generic;
using System.Linq;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Finds a wrong number of entries, key length or number of levels on an index page. Several values can make the page
    /// valid, because the bytes of a key follow no rule. The links between the entries of the page tell the right one: in v4,
    /// each entry links back to those that lead to it.
    /// </summary>
    internal sealed class IndexPageRepairV7
    {
        private const int MAX_KEY_LENGTH = 512; // of v4
        private const int MAX_LEVELS = 32;

        // index, levels, slot, two links, key length and key type
        private const int FRAME_SIZE = 2 + 1 + 1 + 6 + 6 + 2 + 1;
        private const int ADDRESS_SIZE = 6;

        // false entries in front of a row of right ones
        private const int MAX_CHANCES = 3;

        // links to other pages that are checked for one page
        private const int MAX_CHECKS = 8;

        // The page id in the last address of an entry is not zero, so only the other bytes of the address can be
        private const int MAX_ZEROS = 5;

        /// <summary>
        /// One way to read the page
        /// </summary>
        private sealed class Reading
        {
            public PageRepairV7 Repair;
            public List<Entry> Entries;

            // links between entries of the page that both sides confirm, and those that one side does not
            public int Confirmed;
            public int Broken;
        }

        private struct Entry
        {
            public int Position;
            public int Levels;
            public int KeyLength;

            public int DataBlock => this.Position + FRAME_SIZE + this.KeyLength;
            public int Prev => this.DataBlock + ADDRESS_SIZE;
            public int Next => this.Prev + ADDRESS_SIZE;
            public int End => this.DataBlock + ADDRESS_SIZE + this.Levels * 2 * ADDRESS_SIZE;
        }

        private readonly byte[] _buffer;
        private readonly int _end;
        private readonly long _pages;
        private readonly uint _pageID;
        private readonly Func<uint, byte[]> _read;

        private bool _ignoresUpperLevels;

        // position => number of entries from there to the end of the page plus 1, or -1 if they break a rule
        private int[] _rest;

        /// <param name="buffer">Content of the page</param>
        /// <param name="end">Position behind the last byte that is not zero</param>
        /// <param name="pages">Number of pages in the file</param>
        /// <param name="pageID">Number of the page if its header does not tell</param>
        /// <param name="read">Gets the content of another page</param>
        public IndexPageRepairV7(byte[] buffer, int end, long pages, uint? pageID = null, Func<uint, byte[]> read = null)
        {
            _read = read;
            _buffer = buffer;
            _end = end;
            _pages = pages;
            _pageID = pageID ?? BitConverter.ToUInt32(buffer, 0);
        }

        public bool IsIntact(int count)
        {
            var entries = this.ReadEntries(out var isComplete);

            return isComplete && entries.Count == count && this.IsUnique(entries);
        }

        /// <summary>
        /// Number of entries if the page header is lost, or 0 if nothing proves that this is an index page
        /// </summary>
        public int CountWithoutHeader()
        {
            var entries = this.ReadEntries(out var isComplete);

            if (isComplete == false || this.IsUnique(entries) == false) return 0;

            return this.IsLinkedHere(entries, entries) ? entries.Count : 0;
        }

        /// <summary>
        /// Find the entries behind a damaged part: the longest row that follows the rules up to the end of the content, and whose
        /// entries link to each other. Returns the position of the first one, or -1.
        /// </summary>
        public int FindLast(out int count)
        {
            var first = -1;

            count = 0;
            _rest = new int[PageV7.PAGE_SIZE + 1];

            // the first entry is damaged as well, or the page would have been read from there
            for (var position = _end - 1; position > PageV7.PAGE_HEADER_SIZE; position--)
            {
                var rest = this.CountRest(position);

                if (rest <= count) continue;

                first = position;
                count = rest;
            }

            if (first < 0) return -1;

            var entries = new List<Entry>();

            for (var position = first; position < _end; position = entries[entries.Count - 1].End) entries.Add(this.ReadEntry(position));

            // by chance, the end of the damaged part can look like one more entry
            for (var i = 0; i < MAX_CHANCES && entries.Count > 1 && this.IsUnique(entries) == false; i++)
            {
                entries.RemoveAt(0);
                first = entries[0].Position;
                count--;
            }

            if (this.IsUnique(entries) == false) return -1;

            // if the keys have no order, most links of the last entries lead to those in front of the damage
            var indexes = new HashSet<ushort>(entries.Select(x => BitConverter.ToUInt16(_buffer, x.Position)));
            var known = this.ReadEntries(out _).TakeWhile(x => this.IsRight(x) && x.End <= first && indexes.Add(BitConverter.ToUInt16(_buffer, x.Position)));

            return this.IsLinkedHere(known.Concat(entries).ToList(), entries) ? first : -1;
        }

        /// <summary>
        /// The links of the entries prove that they belong to this page
        /// </summary>
        /// <param name="entries">All entries that can be read</param>
        /// <param name="unproven">Those that can be from another page</param>
        private bool IsLinkedHere(List<Entry> entries, List<Entry> unproven)
        {
            var reading = this.Rate(entries, null);

            if (reading.Confirmed > reading.Broken) return true;
            if (_read == null) return false;

            // all neighbours can be on other pages
            var links = unproven.SelectMany(x => new[] { (Entry: x, Link: x.Next), (Entry: x, Link: x.Prev) })
                .Where(x => BitConverter.ToUInt32(_buffer, x.Link) != _pageID && BitConverter.ToUInt32(_buffer, x.Link) != uint.MaxValue)
                .Take(MAX_CHECKS).ToList();

            var confirmed = links.Count(x => this.HasAddress(_read(BitConverter.ToUInt32(_buffer, x.Link)), BitConverter.ToUInt16(_buffer, x.Entry.Position)));

            return reading.Confirmed + confirmed > reading.Broken + links.Count - confirmed;
        }

        /// <summary>
        /// Another index page has the address of an entry of this page
        /// </summary>
        private bool HasAddress(byte[] page, ushort index)
        {
            if (page == null || page[4] != PageV7.TYPE_INDEX) return false;

            for (var i = PageV7.PAGE_HEADER_SIZE; i <= page.Length - ADDRESS_SIZE; i++)
            {
                if (BitConverter.ToUInt32(page, i) == _pageID && BitConverter.ToUInt16(page, i + 4) == index) return true;
            }

            return false;
        }

        /// <summary>
        /// If a program changed a document in place that is a key, v4 can write the old length into the entry, the document or both. It
        /// reads such a key element by element, so this is no damage. Write the right key lengths into the page.
        /// </summary>
        public static void UseRealLengths(byte[] buffer, long pages)
        {
            var count = BitConverter.ToUInt16(buffer, 13);
            var position = PageV7.PAGE_HEADER_SIZE;
            byte[] copy = null;

            for (var i = 0; i < count; i++)
            {
                if (position + FRAME_SIZE > buffer.Length) return;

                var type = (BsonType)buffer[position + 18];
                int length = BitConverter.ToUInt16(buffer, position + 16);

                if (type == BsonType.Document || type == BsonType.Array)
                {
                    if (IndexNodeV7.ReadContainer(buffer, position + FRAME_SIZE - 1, MAX_KEY_LENGTH, out var real) is null) return;

                    if (real != length)
                    {
                        copy = copy ?? (byte[])buffer.Clone();
                        BitConverter.GetBytes((ushort)real).CopyTo(copy, position + 16);
                        length = real;
                    }
                }

                position = new Entry { Position = position, Levels = buffer[position + 2], KeyLength = length }.End;
            }

            if (copy != null && PageRepairV7.IsIntact(copy, pages)) copy.CopyTo(buffer, 0);
        }

        public PageRepairV7 Find(int count)
        {
            var result = this.Find(count, out var isReadable);

            if (result != null || isReadable) return result;

            // a second damage can be in a link of an upper level, which is not needed
            _ignoresUpperLevels = true;

            return this.Find(count, out _);
        }

        private PageRepairV7 Find(int count, out bool isReadable)
        {
            var entries = this.ReadEntries(out var isComplete);
            var readings = new List<Reading>();

            _rest = new int[PageV7.PAGE_SIZE + 1];

            // Wrong entries that look right are rare, so the damage is in the last of them. If all look right, it can be anywhere.
            for (var i = isComplete ? 0 : Math.Max(0, entries.Count - 3); i < entries.Count; i++)
            {
                this.AddChanges(readings, entries, i, count);
            }

            if (isComplete && entries.Count > 0 && this.IsUnique(entries))
            {
                readings.Add(this.Rate(entries, PageRepairV7.Count(entries.Count, count, true)));
            }

            var best = readings.OrderByDescending(x => x.Confirmed).ThenBy(x => x.Broken).ToList();
            var asItIs = this.ReadAsItIs(count);

            isReadable = asItIs != null;

            // A wrong link in an entry moves nothing. The page can be read without a repair.
            if (asItIs != null && (best.Count == 0 || asItIs.Confirmed >= best[0].Confirmed)) return null;

            if (best.Count == 0 || (best.Count > 1 && best[1].Confirmed == best[0].Confirmed && best[1].Broken == best[0].Broken)) return null;

            var found = best[0].Entries.Count;

            if (found > count && this.IsConfirmed(best[0], count) == false) return null;

            // entries that others lead to are missing
            if (found < count && best[0].Broken > 0) return PageRepairV7.Count(found, count, false);

            return best[0].Repair;
        }

        /// <summary>
        /// Part of another index page can have been written over the end of the page. Its entries lead to each other, or to the
        /// page where they were.
        /// </summary>
        private bool IsConfirmed(Reading reading, int first)
        {
            if (reading.Entries.Count == 1) return true;

            var byIndex = reading.Entries.ToDictionary(x => BitConverter.ToUInt16(_buffer, x.Position));

            var links = reading.Entries.Skip(first).SelectMany(x => new[]
            {
                new { PageID = BitConverter.ToUInt32(_buffer, x.Next), IsLinked = this.IsLinked(byIndex, x, x.Next, false) },
                new { PageID = BitConverter.ToUInt32(_buffer, x.Prev), IsLinked = this.IsLinked(byIndex, x, x.Prev, true) }
            }).Where(x => x.PageID != uint.MaxValue).ToList();

            if (links.Any(x => x.IsLinked == false)) return false;

            return links.Any(x => x.IsLinked == true) || links.Select(x => x.PageID).Distinct().Count() > 1;
        }

        private void AddChanges(List<Reading> result, List<Entry> entries, int number, int count)
        {
            var entry = entries[number];

            if (entry.Position + FRAME_SIZE > _buffer.Length) return;

            var levels = _buffer[entry.Position + 2];
            var length = BitConverter.ToUInt16(_buffer, entry.Position + 16);
            var fixedLength = GetKeyLength(_buffer[entry.Position + 18]);
            var first = fixedLength >= 0 ? fixedLength : 0;
            var last = fixedLength >= 0 ? fixedLength : MAX_KEY_LENGTH;

            for (var other = first; other <= last; other++)
            {
                if (other == length) continue;

                this.AddChange(result, entries, number, count, new Entry { Position = entry.Position, Levels = levels, KeyLength = other },
                    () => new PageRepairV7(entry.Position + 16, other, 2, $"the key length of entry {number + 1} of {count} is {length} instead of {other}"));
            }

            for (var other = 1; other <= MAX_LEVELS; other++)
            {
                if (other == levels) continue;

                this.AddChange(result, entries, number, count, new Entry { Position = entry.Position, Levels = other, KeyLength = length },
                    () => new PageRepairV7(entry.Position + 2, other, 1, $"entry {number + 1} of {count} has {levels} levels instead of {other}"));
            }
        }

        private void AddChange(List<Reading> result, List<Entry> entries, int number, int count, Entry changed, Func<PageRepairV7> create)
        {
            // the cheapest check comes first, because there are hundreds of values
            if (changed.End > _buffer.Length || number + 1 + this.CountRest(changed.End) != count || this.IsRight(changed) == false) return;

            var all = entries.Take(number).ToList();

            all.Add(changed);

            while (all[all.Count - 1].End < _end) all.Add(this.ReadEntry(all[all.Count - 1].End));

            if (this.IsUnique(all)) result.Add(this.Rate(all, create()));
        }

        /// <summary>
        /// Number of entries from this position to the end of the page, or a negative number if one of them breaks a rule
        /// </summary>
        private int CountRest(int position)
        {
            if (position >= _end) return position <= _end + MAX_ZEROS ? 0 : -PageV7.PAGE_SIZE;

            if (_rest[position] == 0)
            {
                var entry = this.ReadEntry(position);
                var rest = this.IsRight(entry) ? this.CountRest(entry.End) : -1;

                _rest[position] = rest < 0 ? -1 : rest + 2;
            }

            return _rest[position] < 0 ? -PageV7.PAGE_SIZE : _rest[position] - 1;
        }

        /// <summary>
        /// Read entries up to the zeros behind the last one. If one breaks a rule, it is the last one of the result.
        /// </summary>
        private List<Entry> ReadEntries(out bool isComplete)
        {
            var result = new List<Entry>();
            var position = PageV7.PAGE_HEADER_SIZE;

            isComplete = false;

            while (position < _end)
            {
                var entry = this.ReadEntry(position);

                result.Add(entry);

                if (this.IsRight(entry) == false) return result;

                position = entry.End;
            }

            isComplete = position <= _end + MAX_ZEROS;

            return result;
        }

        /// <summary>
        /// Read the page as its header and its lengths tell, whatever the links are. Returns null if the entries do not end
        /// where the content ends.
        /// </summary>
        private Reading ReadAsItIs(int count)
        {
            var entries = new List<Entry>();
            var position = PageV7.PAGE_HEADER_SIZE;

            for (var i = 0; i < count; i++)
            {
                var entry = this.ReadEntry(position);

                if (position >= _end || entry.Levels < 1 || entry.Levels > MAX_LEVELS || entry.End > _buffer.Length) return null;

                entries.Add(entry);
                position = entry.End;
            }

            // the last address can be damaged, and have zeros only
            if (position < _end || position > _end + ADDRESS_SIZE + MAX_ZEROS || this.IsUnique(entries) == false) return null;

            return this.Rate(entries, null);
        }

        private Entry ReadEntry(int position) => position + FRAME_SIZE > _buffer.Length ?
            new Entry { Position = position } :
            new Entry { Position = position, Levels = _buffer[position + 2], KeyLength = BitConverter.ToUInt16(_buffer, position + 16) };

        /// <summary>
        /// The entry follows all rules of v4
        /// </summary>
        private bool IsRight(Entry entry)
        {
            if (entry.Levels < 1 || entry.Levels > MAX_LEVELS || entry.KeyLength > MAX_KEY_LENGTH || entry.End > _buffer.Length) return false;

            var type = _buffer[entry.Position + 18];
            var fixedLength = GetKeyLength(type);

            if (_buffer[entry.Position + 3] >= PageV7.COLLECTION_INDEXES || type > (byte)BsonType.MaxValue) return false;
            if (fixedLength >= 0 && fixedLength != entry.KeyLength) return false;

            // the data block, and two links for each level
            var end = _ignoresUpperLevels ? entry.DataBlock + 3 * ADDRESS_SIZE : entry.End;

            for (var position = entry.DataBlock; position < end; position += ADDRESS_SIZE)
            {
                if (IsAddress(_buffer, position, _pages) == false) return false;
            }

            return true;
        }

        private bool IsUnique(List<Entry> entries)
        {
            var indexes = new HashSet<ushort>();

            return entries.All(x => indexes.Add(BitConverter.ToUInt16(_buffer, x.Position)));
        }

        private Reading Rate(List<Entry> entries, PageRepairV7 repair)
        {
            var result = new Reading { Entries = entries, Repair = repair };
            var byIndex = entries.ToDictionary(x => BitConverter.ToUInt16(_buffer, x.Position));

            foreach (var entry in entries)
            {
                foreach (var isLinked in new[] { this.IsLinked(byIndex, entry, entry.Next, false), this.IsLinked(byIndex, entry, entry.Prev, true) })
                {
                    if (isLinked == true) result.Confirmed++;
                    if (isLinked == false) result.Broken++;
                }
            }

            return result;
        }

        /// <summary>
        /// Tell if the other entry of a link on the lowest level links back. Returns null if it is on another page.
        /// </summary>
        private bool? IsLinked(Dictionary<ushort, Entry> byIndex, Entry entry, int link, bool isPrev)
        {
            if (BitConverter.ToUInt32(_buffer, link) != _pageID) return null;
            if (byIndex.TryGetValue(BitConverter.ToUInt16(_buffer, link + 4), out var other) == false) return false;

            var back = isPrev ? other.Next : other.Prev;

            return BitConverter.ToUInt32(_buffer, back) == _pageID && BitConverter.ToUInt16(_buffer, back + 4) == BitConverter.ToUInt16(_buffer, entry.Position);
        }

        public static bool IsAddress(byte[] buffer, int position, long pages)
        {
            var pageID = BitConverter.ToUInt32(buffer, position);

            return pageID == uint.MaxValue ? BitConverter.ToUInt16(buffer, position + 4) == ushort.MaxValue : pageID > 1 && pageID < pages;
        }

        /// <summary>
        /// Number of bytes that every key of this type has, or -1
        /// </summary>
        private static int GetKeyLength(byte type)
        {
            switch ((BsonType)type)
            {
                case BsonType.MinValue:
                case BsonType.Null:
                case BsonType.MaxValue: return 0;
                case BsonType.Boolean: return 1;
                case BsonType.Int32: return 4;
                case BsonType.Int64:
                case BsonType.Double:
                case BsonType.DateTime: return 8;
                case BsonType.ObjectId: return 12;
                case BsonType.Decimal:
                case BsonType.Guid: return 16;
                default: return -1;
            }
        }
    }
}
