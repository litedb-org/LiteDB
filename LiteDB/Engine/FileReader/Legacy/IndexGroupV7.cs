using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal sealed partial class IndexMapV7
    {
        private sealed class Index
        {
            public int Collection;
            public string Name;
            public CollectionIndexV7 Info;
            public bool Intact;
            public List<Group> Groups = new List<Group>();
        }

        /// <summary>
        /// Index pages that are joined by confirmed links
        /// </summary>
        private sealed class Group
        {
            public List<uint> Pages = new List<uint>();

            // pages behind links that the other side does not confirm
            public HashSet<uint> Unconfirmed = new HashSet<uint>();

            // pages behind links that are no index pages: their content is lost
            public HashSet<uint> LostPages = new HashSet<uint>();

            // unconfirmed links on level 0: page of the entry and page of the link => number of links
            public Dictionary<(uint From, uint To), int> ForeignLinks = new Dictionary<(uint, uint), int>();

            // broken links on level 0 and damaged pages: page and message
            public List<KeyValuePair<uint, string>> Problems = new List<KeyValuePair<uint, string>>();

            public HashSet<Index> Claims = new HashSet<Index>();
            public Index Owner;

            // a page that was written to a wrong place: its content belongs to another index
            public bool IsMisplaced;
        }
    }
}
