using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// Finds pages of a v7 datafile that were written to a wrong place. Each page header names the page, so if two pages were
    /// exchanged, or a part of the file was moved by some pages, the content is still there.
    /// </summary>
    internal sealed class PagePlacesV7
    {
        private const long SEVERAL = -1;

        private readonly PageReaderV7 _reader;

        // pages that name another place => the place where such a page is, or SEVERAL
        private Dictionary<uint, long> _places;

        // place => the page there is the one that its header names
        private readonly Dictionary<uint, bool> _isPage = new Dictionary<uint, bool>();

        // place => all of that page is there. A hostile file can have many links to a page that is not.
        private readonly Dictionary<uint, bool> _isWhole = new Dictionary<uint, bool>();

        private readonly HashSet<uint> _reported = new HashSet<uint>();
        private readonly HashSet<uint> _lost = new HashSet<uint>();
        private readonly SortedDictionary<uint, uint> _moved = new SortedDictionary<uint, uint>();

        public PagePlacesV7(PageReaderV7 reader)
        {
            _reader = reader;
        }

        /// <summary>
        /// Page => place where its content was read. Exchanged pages have a report of their own.
        /// </summary>
        public IEnumerable<KeyValuePair<uint, uint>> Moved => _moved;

        /// <summary>
        /// Another page was written over the content of this one
        /// </summary>
        public bool IsLost(uint pageID) => _lost.Contains(pageID);

        /// <summary>
        /// Get the content of a page whose place has a page with another name
        /// </summary>
        /// <param name="pageID">Page to get</param>
        /// <param name="buffer">What is at its place</param>
        /// <param name="isAmbiguous">Only the name is wrong, or this is an old copy of the page that it names</param>
        public byte[] Find(uint pageID, byte[] buffer, out bool isAmbiguous)
        {
            var named = BitConverter.ToUInt32(buffer, 0);

            isAmbiguous = false;

            // a page that was never written is all zero, and has content only if it was moved
            if (named < 2) return buffer.IsFullZero() ? this.FindMissing(pageID) ?? buffer : buffer;
            if (named >= _reader.ExpectedPages) return buffer;

            var other = _reader.ReadPlace(named);
            var isInPlace = other != null && BitConverter.ToUInt32(other, 0) == named;
            var isCopy = isInPlace && other.SequenceEqual(buffer);

            // the content at this place belongs to the page that it names
            if (isCopy || (isInPlace == false && this.IsPlace(named, pageID, buffer) && this.IsWhole(buffer, pageID)))
            {
                var found = this.FindMissing(pageID, named);

                if (found != null) return found;

                _lost.Add(pageID);

                if (_reported.Add(pageID)) _reader.OnRepaired?.Invoke(new PageV7(named, buffer), $"Page {pageID} has the content of page {named}, so its own content is lost");

                // an empty page
                return new byte[PageV7.PAGE_SIZE];
            }

            isAmbiguous = isInPlace && other[4] == buffer[4];

            return buffer;
        }

        /// <summary>
        /// Get the content of a page that is not at its place. Returns null if it is nowhere else.
        /// </summary>
        /// <param name="pageID">Page to get</param>
        /// <param name="named">Page whose content is at its place, if known</param>
        public byte[] FindMissing(uint pageID, uint named = 0)
        {
            if (pageID < 2 || pageID >= _reader.ExpectedPages) return null;

            var place = this.GetPlace(pageID);

            if (place < 2) return null;

            var content = _reader.ReadPlace((uint)place);

            // only a part of the page can be at the wrong place
            if (this.IsWhole(content, (uint)place) == false) return null;

            if (place != named)
            {
                _moved[pageID] = (uint)place;
            }
            else if (_reported.Add(Math.Min(pageID, named)))
            {
                _reader.OnRepaired?.Invoke(new PageV7(pageID, content), $"Pages {pageID} and {named} were exchanged, as both page headers tell. Each was read from the place of the other");
            }

            return content;
        }

        /// <summary>
        /// Get the pages that are at another place, because the file ends in front of their own one
        /// </summary>
        public List<uint> GetCutOff()
        {
            if (_reader.IsInterrupted || _reader.FilePages >= _reader.ExpectedPages) return new List<uint>();
            if (_places == null) this.Load();

            return _places.Where(x => x.Value != SEVERAL && x.Key >= _reader.FilePages && x.Key < _reader.ExpectedPages).Select(x => x.Key).OrderBy(x => x).ToList();
        }

        /// <summary>
        /// All of the page is at this place. If it is too damaged to tell, the page that it was exchanged with can still prove that.
        /// </summary>
        private bool IsWhole(byte[] buffer, uint place)
        {
            if (_isWhole.TryGetValue(place, out var result)) return result;

            return _isWhole[place] = this.IsPage(buffer, place) || this.IsExchanged(buffer, place);
        }

        /// <summary>
        /// The page is damaged, and the intact page at the place that it names also names this place
        /// </summary>
        private bool IsExchanged(byte[] buffer, uint place)
        {
            // the content can be read, and it belongs to this place
            if (PageRepairV7.IsIntact(buffer, _reader.MaxPages) || PageRepairV7.Find(buffer, _reader.MaxPages) != null) return false;

            var named = BitConverter.ToUInt32(buffer, 0);
            var other = named < 2 ? null : _reader.ReadPlace(named);

            if (other == null || BitConverter.ToUInt32(other, 0) != place) return false;

            // a type that no page can have is damaged as well
            if (other[4] != buffer[4] && buffer[4] >= PageV7.TYPE_COLLECTION && buffer[4] <= PageV7.TYPE_EXTEND) return false;
            if (PageRepairV7.IsIntact(other, _reader.MaxPages) == false || this.IsPage(other, named) == false) return false;

            // if only the headers of two extend pages were exchanged, one page has more content than its header counts, and the other less
            return other[4] != PageV7.TYPE_EXTEND || PageRepairV7.GetEnd(other) > PageV7.PAGE_HEADER_SIZE + BitConverter.ToUInt16(other, 13) - 16;
        }

        /// <summary>
        /// Tell if this is the page that its header names. If only the header was exchanged, the content follows no rule, or the
        /// links between the entries of an index page name the place where it is.
        /// </summary>
        private bool IsPage(byte[] buffer, uint place)
        {
            if (_isPage.TryGetValue(place, out var result)) return result;

            var isIntact = PageRepairV7.IsIntact(buffer, _reader.MaxPages);
            var repair = isIntact ? null : PageRepairV7.Find(buffer, _reader.MaxPages);

            if (isIntact || repair != null)
            {
                var copy = (byte[])buffer.Clone();

                repair?.Apply(copy);

                var page = new PageV7(place, copy, repair);

                result = CountLinks(page, page.NamedPageID) >= CountLinks(page, place);
            }

            return _isPage[place] = result;
        }

        /// <summary>
        /// Count the links inside of an index page that are right if the page has this number. A page can have more links to one other
        /// page than to itself, but the entry behind such a link does not link back.
        /// </summary>
        private static int CountLinks(PageV7 page, uint pageID) => page.Nodes.Count(x =>
            x.Next[0].PageID == pageID && page.FindNode(x.Next[0].Index)?.Prev[0].Equals(new AddressV7(pageID, x.Position.Index)) == true);

        /// <summary>
        /// This is the place that has a page, or one of several places with the same content
        /// </summary>
        private bool IsPlace(uint pageID, uint place, byte[] buffer)
        {
            var found = this.GetPlace(pageID);

            return found == place || (found > 1 && _reader.ReadPlace((uint)found).SequenceEqual(buffer));
        }

        /// <summary>
        /// Get the place with a page of this name, which is not its own place. Returns 0 if there is none, and SEVERAL if there are
        /// several with different contents.
        /// </summary>
        private long GetPlace(uint pageID)
        {
            if (_places == null) this.Load();

            return _places.TryGetValue(pageID, out var place) ? place : 0;
        }

        private void Load()
        {
            _places = new Dictionary<uint, long>();

            var end = _reader.UsedPages;

            for (long position = 2; position < end; position++) this.AddPlace(position);

            if (end >= _reader.FilePages || end < 3 || _reader.IsInterrupted) return;

            // If pages were added in the middle of the file, the last ones are behind its end. Otherwise, only old copies are there.
            var moved = end - 1 - BitConverter.ToUInt32(_reader.ReadPlace((uint)end - 1), 0);

            // the added pages can reach the end, so the last place tells the same
            if (BitConverter.ToUInt32(_reader.ReadPlace((uint)_reader.FilePages - 1), 0) == end - 1) moved = _reader.FilePages - end;

            for (var position = end; position < Math.Min(end + moved, _reader.FilePages); position++) this.AddPlace(position);
        }

        private void AddPlace(long position)
        {
            var named = BitConverter.ToUInt32(_reader.ReadPlace((uint)position), 0);

            if (named < 2 || named == position) return;

            // an added page can be a copy of the right one
            if (_places.TryGetValue(named, out var other) == false) _places[named] = position;
            else if (other != SEVERAL && _reader.ReadPlace((uint)other).SequenceEqual(_reader.ReadPlace((uint)position)) == false) _places[named] = SEVERAL;
        }
    }
}
