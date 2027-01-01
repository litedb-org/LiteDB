using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Set of data block addresses. Uses a few bytes for each data page, because v4 gives the blocks
    /// of a page the lowest free indexes.
    /// </summary>
    internal sealed class BlockSetV7
    {
        private const int BITMAP_SIZE = 64;

        private readonly Dictionary<uint, ulong> _pages = new Dictionary<uint, ulong>();
        private readonly HashSet<AddressV7> _others = new HashSet<AddressV7>();

        /// <summary>
        /// Returns false if the address was already in the set.
        /// </summary>
        public bool Add(AddressV7 address)
        {
            if (address.Index >= BITMAP_SIZE) return _others.Add(address);

            _pages.TryGetValue(address.PageID, out var bits);

            var bit = 1UL << address.Index;

            if ((bits & bit) != 0) return false;

            _pages[address.PageID] = bits | bit;
            return true;
        }

        public bool Contains(AddressV7 address)
        {
            if (address.Index >= BITMAP_SIZE) return _others.Contains(address);

            return _pages.TryGetValue(address.PageID, out var bits) && (bits & (1UL << address.Index)) != 0;
        }
    }
}
