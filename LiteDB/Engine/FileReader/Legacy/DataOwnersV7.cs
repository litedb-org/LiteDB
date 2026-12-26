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
            // the collection with the most entries
            public int Collection;
            public int Count;

            // entries of all collections, and the number of each one if there are several
            public int All;
            public Dictionary<int, int> Counts;

            // number of its entries without those of all others together
            public int Lead => this.Count * 2 - this.All;
        }

        private readonly Dictionary<uint, Vote> _votes = new Dictionary<uint, Vote>();
        private readonly BlockSetV7 _referenced = new BlockSetV7();
        private readonly HashSet<AddressV7> _contested = new HashSet<AddressV7>();

        /// <summary>
        /// Entries of different collections name the same page
        /// </summary>
        public bool HasConflict { get; private set; }

        public void Add(int collection, AddressV7 block, bool primary)
        {
            if (primary && _referenced.Add(block) == false) _contested.Add(block);

            if (_votes.TryGetValue(block.PageID, out var vote) == false) vote.Collection = collection;

            vote.All++;

            if (vote.Collection == collection)
            {
                vote.Count++;
                if (vote.Counts != null) vote.Counts[collection] = vote.Count;
            }
            else
            {
                this.HasConflict = true;

                vote.Counts = vote.Counts ?? new Dictionary<int, int> { [vote.Collection] = vote.Count };
                vote.Counts.TryGetValue(collection, out var count);
                vote.Counts[collection] = ++count;

                if (count > vote.Count)
                {
                    vote.Collection = collection;
                    vote.Count = count;
                }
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
            if (_votes.TryGetValue(pageID, out var vote) == false || vote.Lead <= 0) return DataOwnerV7.Unknown;
            if (vote.Collection != collection) return DataOwnerV7.Other;

            return vote.Lead == 1 ? DataOwnerV7.Likely : DataOwnerV7.Same;
        }
    }
}
