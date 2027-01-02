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
        /// Validate a slot and return where its segment is in this page, without creating a slice
        /// </summary>
        internal void Locate(byte index, out ushort position, out ushort length)
        {
            this.EnsurePageOwnership();
            ENSURE(this.ItemsCount > 0, "should have items in this page");
            ENSURE(this.HighestIndex != byte.MaxValue, "should have at least 1 index in this page");
            ENSURE(index <= this.HighestIndex, "get only index below highest index");

            // read slot address
            var positionAddr = CalcPositionAddr(index);
            var lengthAddr = CalcLengthAddr(index);

            // read segment position/length
            position = _buffer.ReadUInt16(positionAddr);
            length = _buffer.ReadUInt16(lengthAddr);

            ENSURE(this.IsValidPos(position), "invalid segment position in index footer: {0}/{1}", this, index);
            ENSURE(this.IsValidLen(position, length), "invalid segment length in index footer: {0}/{1}", this, index);
        }

        /// <summary>
        /// Page bytes for a located segment. Test builds apply the ownership checks of a segment slice
        /// </summary>
        internal PageBuffer SegmentBuffer
        {
            get
            {
#if DEBUG || TESTING
                ENSURE(_buffer.Generation == _ownerFrameGeneration, "buffer slice belongs to a recycled cache frame");
                ENSURE(_ownerSnapshot == null || _ownerSnapshot.Epoch == _ownerSnapshotEpoch, "buffer slice belongs to a cleared snapshot");
#endif
                return _buffer;
            }
        }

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

        /// <summary>
        /// The bytes of a new slot were free space, where 5.x can have left some behind. When the highest index is
        /// damaged they are the slot of a segment in use.
        /// </summary>
        private void ClearNewSlot(byte index)
        {
            var positionAddr = CalcPositionAddr(index);
            var lengthAddr = CalcLengthAddr(index);

            if (_buffer.ReadUInt16(positionAddr) == 0 && _buffer.ReadUInt16(lengthAddr) == 0) return;

            this.EnsureCounters();

            _buffer.Write((ushort)0, positionAddr);
            _buffer.Write((ushort)0, lengthAddr);
        }

        /// <summary>A damaged highest index hides segments in use, which the counters of the page still include.</summary>
        private void EnsureCounters()
        {
            int items = 0, bytes = 0;

            for (var i = 0; i <= this.HighestIndex && i < byte.MaxValue; i++)
            {
                if (_buffer.ReadUInt16(CalcPositionAddr((byte)i)) == 0) continue;

                items++;
                bytes += _buffer.ReadUInt16(CalcLengthAddr((byte)i));
            }

            // Without a highest index the page is empty
            if (this.HighestIndex == byte.MaxValue) items = bytes = 0;

            ENSURE(items == this.ItemsCount && bytes == this.UsedBytes, "the slots of the page do not match its counters");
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
