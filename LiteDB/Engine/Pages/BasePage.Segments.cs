using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class BasePage
    {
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
            ENSURE(this.IsValidLen(length), "invalid segment length in index footer: {0}/{1}", this, index);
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
    }
}
