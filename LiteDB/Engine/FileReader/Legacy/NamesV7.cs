using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Gives the collections and indexes of a v7 datafile names that the current version accepts. The same file always
    /// gives the same names, and two names of the file never become one.
    /// </summary>
    internal static class NamesV7
    {
        // no renamed collection may become one of these: they have a meaning of their own
        private static readonly string[] _reserved = { "_files", "_chunks", RebuildOptions.ERRORS_COLLECTION };

        /// <summary>
        /// New name of each collection. A v4 name can have dashes, which become underscores, and a digit in front,
        /// which gets an underscore before it.
        /// </summary>
        /// <param name="collections">Names of all collections</param>
        /// <param name="pageNames">Name on the page of each collection: no other collection gets it as its new name</param>
        public static Dictionary<string, string> GetCollections(IEnumerable<string> collections, Dictionary<string, string> pageNames = null)
        {
            var names = collections.ToList();
            var valid = names.Where(x => x.IsWord() && !x.StartsWith("$")).ToList();
            var used = new HashSet<string>(valid.Concat(_reserved), StringComparer.OrdinalIgnoreCase);
            var result = valid.ToDictionary(x => x, x => x);

            foreach (var name in names.Where(x => !result.ContainsKey(x)).ToList())
            {
                var word = new string(name.Select(x => x != '$' && Tokenizer.IsWordChar(x, false) ? x : '_').ToArray());

                var others = new HashSet<string>(used, StringComparer.OrdinalIgnoreCase);

                if (pageNames != null) others.UnionWith(pageNames.Where(x => x.Key != name).Select(x => x.Value));

                result[name] = MakeUnique(word.IsWord() ? word : "_" + word, int.MaxValue, others);
                used.Add(result[name]);
            }

            return result;
        }

        /// <summary>
        /// New name of each index, in the same order. Only letters and digits stay, as in the default index names of the
        /// current version, but at most 32. A name that does not change has priority over one that becomes equal to it.
        /// </summary>
        public static string[] GetIndexes(IList<string> indexes)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            var result = new string[indexes.Count];

            foreach (var changed in new[] { false, true })
            {
                for (var i = 0; i < indexes.Count; i++)
                {
                    var name = CleanIndex(indexes[i]);

                    if (name != indexes[i] != changed) continue;

                    result[i] = MakeUnique(name.IsWord() ? name : name.Length == 0 ? "index" : "_" + name, INDEX_NAME_MAX_LENGTH, used);
                }
            }

            return result;
        }

        /// <summary>
        /// The new name of an index if no other one has it and it is valid
        /// </summary>
        public static string CleanIndex(string name)
        {
            name = Regex.Replace(name, "[^a-z0-9]", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            return name.Length > INDEX_NAME_MAX_LENGTH ? name.Substring(0, INDEX_NAME_MAX_LENGTH) : name;
        }

        private static string MakeUnique(string name, int maxLength, HashSet<string> used)
        {
            var result = name.Length > maxLength ? name.Substring(0, maxLength) : name;

            for (var number = 2; used.Add(result) == false; number++)
            {
                var suffix = "_" + number;

                result = name.Substring(0, Math.Min(name.Length, maxLength - suffix.Length)) + suffix;
            }

            return result;
        }
    }
}
