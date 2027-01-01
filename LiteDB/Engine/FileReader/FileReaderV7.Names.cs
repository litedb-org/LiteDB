using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// The names of the collections
    /// </summary>
    internal partial class FileReaderV7
    {
        /// <summary>
        /// Find a valid name for each collection. Everything in this reader uses the v4 name, except for its callers
        /// and the report.
        /// </summary>
        private void RenameCollections()
        {
            // a name can be lost in the header and still be on its page: no other collection may take it
            var names = NamesV7.GetCollections(_names, _collections.ToDictionary(x => x.Key, x => x.Value.CollectionName ?? ""));

            foreach (var name in _names) _sources.Add(names[name], name);

            _report.Rename(names);

            foreach (var name in _names.Where(x => names[x] != x))
            {
                var isRead = _collections.TryGetValue(name, out var page);

                _report.Add(name, isRead ? page.PageID : 0, PageType.Collection, $"Collection `{name}` " + (isRead ? $"was imported with the name `{names[name]}`" : $"has the name `{names[name]}` in this version. It is empty, because its page cannot be read"),
                    LiteException.InvalidCollectionName(name, "it is not valid in this version"));
            }
        }

        /// <summary>
        /// Get the name of a collection from the header and from its page. If they differ, one of them is damaged, or the
        /// link between them. Returns null if the page can belong to another collection.
        /// </summary>
        private string GetName(KeyValuePair<string, uint> entry, PageV7 page, ref string error)
        {
            var entries = _reader.Header.Collections;

            if (entry.Key == page.CollectionName) return entry.Key;

            // another entry leads to a page with this name, so the name on this page is damaged, not the link
            var isPageNameWrong = entries.Any(x => x.Value != entry.Value && IsSameName(x.Key, page.CollectionName) &&
                _reader.ReadPage(x.Value, out _) is PageV7 other && IsIntact(other) && IsSameName(other.CollectionName, x.Key));

            if (entries.Count(x => x.Value == entry.Value) > 1 || (isPageNameWrong == false && entries.Any(x => x.Value != entry.Value && IsSameName(x.Key, page.CollectionName))))
            {
                error = $"page {page.PageID} belongs to collection `{ReportV7.Shorten(page.CollectionName ?? "")}`";
                return null;
            }

            // two entries with the same name: the page tells the right one
            var isAmbiguous = entries.Count(x => IsSameName(x.Key, entry.Key)) > 1;

            // the collection of this name has its own page, so the link between them is damaged
            if (isAmbiguous == false && this.GetIntactPages()[entry.Key].Any(x => x.Key != entry.Value))
            {
                error = $"page {page.PageID} belongs to collection `{ReportV7.Shorten(page.CollectionName ?? "")}`";
                return null;
            }

            // of two names, a damaged one is more likely to break the rules of this version
            var isUsable = IsValidName(entry.Key) && isAmbiguous == false && (isPageNameWrong || entry.Key.IsWord() || IsValidName(page.CollectionName) == false || page.CollectionName.IsWord() == false);
            var name = isUsable ? entry.Key : page.CollectionName;

            if (IsValidName(name) == false || _collections.ContainsKey(name))
            {
                error = $"the header and page {page.PageID} have no usable name for it";
                return null;
            }

            if (page.CollectionName != null) _report.Add(name, page.PageID, PageType.Collection, $"The header names a collection `{ReportV7.Shorten(entry.Key)}`, but its page {page.PageID} names it `{ReportV7.Shorten(page.CollectionName ?? "")}`. It was copied as `{name}`");

            return name;
        }
    }
}
