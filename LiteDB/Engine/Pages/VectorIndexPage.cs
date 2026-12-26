using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal sealed class VectorIndexPage : BasePage
    {
        public VectorIndexPage(PageBuffer buffer)
            : base(buffer)
        {
            ENSURE(this.PageType == PageType.VectorIndex, "page type must be vector index page");

            if (this.PageType != PageType.VectorIndex) throw LiteException.InvalidPageType(PageType.VectorIndex, this);
        }

        public VectorIndexPage(PageBuffer buffer, uint pageID)
            : base(buffer, pageID, PageType.VectorIndex)
        {
        }

        public VectorIndexNode GetNode(byte index)
        {
            var segment = base.Get(index);

            return new VectorIndexNode(this, index, segment);
        }

        public VectorIndexNode InsertNode(PageAddress dataBlock, float[] vector, int bytesLength, byte levelCount, PageAddress externalVector)
        {
            var segment = base.Insert((ushort)bytesLength, out var index);

            return new VectorIndexNode(this, index, segment, dataBlock, vector, levelCount, externalVector);
        }

        public void DeleteNode(byte index)
        {
            base.Delete(index);
        }

        public IEnumerable<VectorIndexNode> GetNodes()
        {
            foreach (var index in base.GetUsedIndexs())
            {
                yield return this.GetNode(index);
            }
        }

        /// <summary>
        /// Slot 0 is the list of pages that take another node, slot 1 is no list. All nodes of an index have the same length.
        /// Pages with less than MAX_INDEX_LENGTH free bytes stay off the list for short nodes as well, as in existing files.
        /// </summary>
        public static byte FreeListSlot(int freeBytes, int nodeLength)
        {
            ENSURE(freeBytes >= 0, "freeBytes must be positive");

            return freeBytes >= Math.Max(MAX_INDEX_LENGTH, nodeLength + SLOT_SIZE) ? (byte)0 : (byte)1;
        }
    }
}
