using System;
using System.Collections.Generic;
using System.Text;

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

        public ReportV7(IList<FileReaderError> errors)
        {
            _errors = errors;
        }

        public void Add(string collection, uint pageID, PageType pageType, string message, Exception exception = null)
        {
            _errors.Add(new FileReaderError
            {
                Origin = FileOrigin.Data,
                Position = (long)pageID * PageV7.PAGE_SIZE,
                PageID = pageID,
                PageType = pageType,
                Collection = collection,
                Message = message,
                Exception = exception
            });
        }

        /// <summary>
        /// Fewer documents were read than v4 counted
        /// </summary>
        public void AddCount(string collection, long expected, long copied)
        {
            _counts.Add(new KeyValuePair<string, string>(collection, $"v4 counted {expected} documents in collection `{collection}`, and {copied} were read"));
        }

        /// <summary>
        /// Add the counts at the end of the report
        /// </summary>
        public void Complete()
        {
            foreach (var count in _counts) this.Add(count.Key, 0, PageType.Collection, count.Value);

            _counts.Clear();
        }

        /// <summary>
        /// Cut a long text, and replace halves of surrogate pairs: they cannot be stored
        /// </summary>
        public static string Shorten(string text, int length = MAX_TEXT_LENGTH)
        {
            var result = text.Length <= length ? text : text.Substring(0, char.IsHighSurrogate(text[length - 1]) ? length - 1 : length) + "...";

            return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(result));
        }

        public static string Shorten(BsonValue value)
        {
            if (value.IsString) return "\"" + Shorten(value.AsString) + "\"";

            var size = value.GetBytesCount(true);

            return size > MAX_VALUE_SIZE ? $"({value.Type} of {size} bytes)" : Shorten(value.ToString());
        }
    }
}
