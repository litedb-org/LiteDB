using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using static LiteDB.Constants;

namespace LiteDB
{
    internal static class HashSetExtensions
    {
        public static HashSet<T> AddRange<T>(this HashSet<T> hash, IEnumerable<T> items)
        {
            if (items == null) return hash;

            foreach(var item in items)
            {
                hash.Add(item);
            }

            return hash;
        }

        /// <summary>
        /// Same as above for another set, without creating an enumerator object
        /// </summary>
        public static HashSet<T> AddRange<T>(this HashSet<T> hash, HashSet<T> items)
        {
            if (items == null) return hash;

            foreach (var item in items)
            {
                hash.Add(item);
            }

            return hash;
        }

        /// <summary>
        /// Same result and exceptions as Enumerable.Single, without creating an enumerator object
        /// </summary>
        public static T OnlyItem<T>(this HashSet<T> hash)
        {
            if (hash.Count == 1)
            {
                foreach (var item in hash) return item;
            }

            return hash.Single();
        }
    }
}