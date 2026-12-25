using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Collects what a v7 datafile lost. The rebuild stores it in the `_rebuild_errors` collection.
    /// </summary>
    internal sealed class ReportV7
    {
        // each part of a message that comes from the file is short, whatever the file contains
        private const int MAX_TEXT_LENGTH = 100;
        private const int MAX_VALUE_SIZE = 1000;

        private readonly IList<FileReaderError> _errors;
        private readonly List<KeyValuePair<string, string>> _counts = new List<KeyValuePair<string, string>>();

        // new names of the collections by their v4 names
        private Dictionary<string, string> _names;

        public ReportV7(IList<FileReaderError> errors)
        {
            _errors = errors;
        }

        /// <summary>
        /// Name the collections in the reports as they are named in the new file
        /// </summary>
        public void Rename(Dictionary<string, string> names)
        {
            _names = names;

            foreach (var error in _errors) error.Collection = this.GetName(error.Collection);
        }

        private string GetName(string collection) =>
            collection != null && _names != null && _names.TryGetValue(collection, out var name) ? name : collection;

        public void Add(string collection, uint pageID, PageType pageType, string message, Exception exception = null)
        {
            _errors.Add(new FileReaderError
            {
                Origin = FileOrigin.Data,
                Position = (long)pageID * PageV7.PAGE_SIZE,
                PageID = pageID,
                PageType = pageType,
                Collection = this.GetName(collection),
                Message = message,
                Exception = exception ?? PageV7.Damaged(message)
            });
        }

        /// <summary>
        /// Fewer documents were read than v4 counted
        /// </summary>
        public void AddCount(string collection, long expected, long copied)
        {
            _counts.Add(new KeyValuePair<string, string>(collection, $"v4 counted {expected} documents in collection `{collection}`, and {copied} were copied"));
        }

        /// <summary>
        /// Add the counts. A wrong count alone tells nothing: v4 itself does not check it.
        /// </summary>
        public void Complete()
        {
            if (_errors.Count > 0)
            {
                foreach (var count in _counts) this.Add(count.Key, 0, PageType.Collection, count.Value);
            }

            _counts.Clear();
        }

        public static string Shorten(string text) => text.Length <= MAX_TEXT_LENGTH ? text : text.Substring(0, MAX_TEXT_LENGTH) + "...";

        public static string Shorten(BsonValue value)
        {
            if (value.IsString) return "\"" + Shorten(value.AsString) + "\"";

            var size = value.GetBytesCount(true);

            return size > MAX_VALUE_SIZE ? $"({value.Type} of {size} bytes)" : Shorten(value.ToString());
        }
    }
}
