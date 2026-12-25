using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal enum DataOwnerV7
    {
        /// <summary>No index entry, or as many entries of this collection as of others, name the page</summary>
        Unknown,

        /// <summary>One index entry more of this collection than of others names the page</summary>
        Likely,

        /// <summary>Most index entries that name the page are of this collection</summary>
        Same,

        /// <summary>Most index entries that name the page are of another collection</summary>
        Other
    }

    /// <summary>
    /// Finds the collection of each data page of a v7 datafile, which the page itself does not name, by a majority
    /// vote of the index entries that lead to it.
    /// </summary>
    internal sealed class DataOwnersV7
    {
        private struct Vote
        {
            public int Collection;
            public int Lead;
        }

        private readonly Dictionary<uint, Vote> _votes = new Dictionary<uint, Vote>();
        private readonly BlockSetV7 _referenced = new BlockSetV7();
        private readonly HashSet<AddressV7> _contested = new HashSet<AddressV7>();

        /// <summary>
        /// Entries of different collections name the same page
        /// </summary>
        public bool HasConflict { get; private set; }

        public bool IsEmpty => _votes.Count == 0;

        public void Add(int collection, AddressV7 block, bool primary)
        {
            if (primary && _referenced.Add(block) == false) _contested.Add(block);

            if (_votes.TryGetValue(block.PageID, out var vote) == false || vote.Lead == 0)
            {
                vote.Collection = collection;
            }

            if (vote.Collection == collection)
            {
                vote.Lead++;
            }
            else
            {
                vote.Lead--;
                this.HasConflict = true;
            }

            _votes[block.PageID] = vote;
        }

        /// <summary>
        /// More than one _id index entry names this data block
        /// </summary>
        public bool IsContested(AddressV7 block) => _contested.Contains(block);

        /// <summary>
        /// An _id index entry names this data block
        /// </summary>
        public bool IsReferenced(AddressV7 block) => _referenced.Contains(block);

        public DataOwnerV7 GetOwner(int collection, uint pageID)
        {
            if (_votes.TryGetValue(pageID, out var vote) == false || vote.Lead == 0) return DataOwnerV7.Unknown;
            if (vote.Collection != collection) return DataOwnerV7.Other;

            return vote.Lead == 1 ? DataOwnerV7.Likely : DataOwnerV7.Same;
        }
    }
}
