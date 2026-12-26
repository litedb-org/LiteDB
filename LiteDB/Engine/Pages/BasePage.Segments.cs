using System;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class BasePage
    {
        [ThreadStatic]
        private static ulong[] _usedBits;

        private bool _segmentsChecked;

        /// <summary>
        /// Removing or growing a segment clears its bytes. When the footer holds a damaged position or length these are
        /// the bytes of another segment, so check all of them before the first change of a loaded page.
        /// </summary>
        internal void EnsureSeparateSegments()
        {
            if (_segmentsChecked) return;

            if (!this.IsAscending()) this.EnsureNoOverlap();

            _segmentsChecked = true;
        }

        /// <summary>The usual page, filled in the order of its slots, is right when each segment starts after the last one.</summary>
        private bool IsAscending()
        {
            var end = PAGE_HEADER_SIZE;

            for (var index = 0; index <= this.HighestIndex; index++)
            {
                var position = _buffer.ReadUInt16(CalcPositionAddr((byte)index));

                if (position == 0) continue;
                if (position < end) return false;

                var length = _buffer.ReadUInt16(CalcLengthAddr((byte)index));

                if (length == 0) return false;

                end = position + length;
            }

            return end <= this.NextFreePosition && end <= PAGE_SIZE - this.FooterSize;
        }

        private void EnsureNoOverlap()
        {
            var used = _usedBits ??= new ulong[PAGE_SIZE / 64];
            Array.Clear(used, 0, used.Length);

            for (var index = 0; index <= this.HighestIndex; index++)
            {
                var position = _buffer.ReadUInt16(CalcPositionAddr((byte)index));

                if (position == 0) continue;

                var length = _buffer.ReadUInt16(CalcLengthAddr((byte)index));

                if (!this.IsValidPos(position) || !this.IsValidLen(position, length) || position + length > this.NextFreePosition ||
                    !TryMark(used, position, position + length))
                {
                    ENSURE(false, "segment {0} of page {1} overlaps another one or the free space", index, this.PageID);
                }
            }
        }

        private static bool TryMark(ulong[] used, int start, int end)
        {
            var first = start / 64;
            var last = (end - 1) / 64;

            for (var word = first; word <= last; word++)
            {
                var bits = ulong.MaxValue;

                if (word == first) bits &= ulong.MaxValue << (start % 64);
                if (word == last) bits &= ulong.MaxValue >> (63 - (end - 1) % 64);
                if ((used[word] & bits) != 0) return false;

                used[word] |= bits;
            }

            return true;
        }
    }
}
