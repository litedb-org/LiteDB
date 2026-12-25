using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Internal class to read old LiteDB v4 database version (datafile v7 structure).
    /// Damage never stops the reader: it returns every document it can reach and adds an error for each one it cannot.
    /// Only an unreadable header, a wrong password and I/O errors are thrown.
    /// </summary>
    internal class FileReaderV7 : IFileReader
    {
        private const int MAX_EXPRESSION_SYMBOLS = 300;

        private readonly EngineSettings _settings;
        private readonly ReportV7 _report;

        private PageReaderV7 _reader;
        private DocumentReaderV7 _documents;

        // collections with a readable page
        private readonly Dictionary<string, PageV7> _collections = new Dictionary<string, PageV7>(StringComparer.OrdinalIgnoreCase);

        // names of all collections, also of those that lost their page
        private readonly List<string> _names = new List<string>();

        private readonly HashSet<string> _finished = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool _disposedValue;

        public IDictionary<string, BsonValue> GetPragmas() => new Dictionary<string, BsonValue>()
        {
            { Pragmas.USER_VERSION, (int)_reader.Header.UserVersion },
            { Pragmas.CHECKPOINT, 1000 },
            { Pragmas.TIMEOUT, 60 },
            { Pragmas.LIMIT_SIZE, long.MaxValue },
            { Pragmas.UTC_DATE, true },
        };

        public FileReaderV7(EngineSettings settings, IList<FileReaderError> errors)
        {
            _settings = settings;
            _report = new ReportV7(errors);
        }

        public void Open()
        {
            this.CheckJournalFile();

            var streamFactory = _settings.CreateDataFactory(false);

            // open datafile from stream factory
            var stream = streamFactory.GetStream(true, true);

            try
            {
                _reader = new PageReaderV7(stream, _settings.Password);
            }
            catch
            {
                stream.Dispose();
                throw;
            }

            this.LoadCollections();
        }

        /// <summary>
        /// Check header slots to test if data file is a LiteDB FILE_VERSION = v7
        /// </summary>
        public static bool IsVersion(byte[] buffer)
        {
            var header = Encoding.UTF8.GetString(buffer, 25, HeaderPage.HEADER_INFO.Length);
            var version = buffer[52];

            return (header == HeaderPage.HEADER_INFO && version == 7);
        }

        /// <summary>
        /// Read all collection based on header page
        /// </summary>
        public IEnumerable<string> GetCollections()
        {
            foreach (var collection in _names)
            {
                yield return collection;
            }

            // the caller has read all documents, so what is left has no collection
            if (_names.All(_finished.Contains) == false) yield break;

            _documents.ReportUnreachable();
            _report.Complete();
        }

        /// <summary>
        /// Read all indexes from all collection pages (except _id index)
        /// </summary>
        public IEnumerable<IndexInfo> GetIndexes(string collection)
        {
            if (_collections.TryGetValue(collection, out var page) == false) yield break;

            foreach (var index in page.Indexes.Where(x => x.Slot > 0))
            {
                var name = Regex.Replace(index.Name, @"[^a-z0-9]", "", RegexOptions.IgnoreCase | RegexOptions.Compiled);

                if (name.Length > INDEX_NAME_MAX_LENGTH)
                {
                    name = name.Substring(0, INDEX_NAME_MAX_LENGTH);
                }

                if (TryCheckIndex(name, index, out var error) == false)
                {
                    _report.Add(collection, page.PageID, PageType.Collection, $"Index `{ReportV7.Shorten(index.Name)}` of collection `{collection}` was not created: {error}");
                    continue;
                }

                yield return new IndexInfo
                {
                    Collection = collection,
                    Name = name,
                    Expression = index.Expression,
                    Unique = index.Unique
                };
            }
        }

        /// <summary>
        /// Get all documents of a collection that any of its indexes still names
        /// </summary>
        public IEnumerable<BsonDocument> GetDocuments(string collection)
        {
            if (_collections.TryGetValue(collection, out var page))
            {
                foreach (var doc in _documents.Read(collection, page.DocumentCount)) yield return doc;
            }

            _finished.Add(collection);
        }

        /// <summary>
        /// LiteDB v3 keeps the original pages of an unfinished write in a second file, and restores them when it opens
        /// the database. Only v3 can tell whether they still belong to the file, so refuse to guess.
        /// </summary>
        private void CheckJournalFile()
        {
            if (string.IsNullOrEmpty(_settings.Filename) || _settings.DataStream != null) return;

            var journal = new FileInfo(FileHelper.GetSuffixFile(_settings.Filename, "-journal", false));

            if (journal.Exists == false || journal.Length < PageV7.PAGE_SIZE) return;

            throw new LiteException(LiteException.INVALID_DATAFILE_STATE, $"The journal file '{journal.FullName}' shows that LiteDB v3 did not finish a write to this database. Open the database once with LiteDB v3, which repairs it, and then upgrade it. If the database was used after the date of the journal file, delete the journal file instead.");
        }

        private void LoadCollections()
        {
            var header = _reader.Header;
            var allReadable = header.Damage == null;

            _reader.OnMisnamed = page => _report.Add(null, page.PageID, page.PageType == PageV7.TYPE_EXTEND ? PageType.Data : (PageType)page.PageType, $"Page {page.PageID} names itself {page.NamedPageID}. Its content is used only where something else confirms it");

            if (header.Damage != null)
            {
                _report.Add(null, 0, PageType.Header, $"The list of collections is damaged behind entry {header.Collections.Count}: {header.Damage}");
            }

            if (_reader.FilePages < _reader.ExpectedPages)
            {
                _report.Add(null, 0, PageType.Header, $"The file is truncated: it has {_reader.FilePages} of {_reader.ExpectedPages} pages");
            }

            foreach (var entry in header.Collections)
            {
                var page = _reader.ReadPage(entry.Value, PageV7.TYPE_COLLECTION, out var error);
                var name = page == null ? entry.Key : this.GetName(entry, page, ref error);

                if (page == null || name == null)
                {
                    _report.Add(entry.Key, entry.Value, PageType.Collection, $"Collection `{ReportV7.Shorten(entry.Key)}` cannot be read: {error}");
                    allReadable = false;

                    // an entry with a damaged name is no reason to create a collection
                    if (IsValidName(entry.Key) && _names.Contains(entry.Key, StringComparer.OrdinalIgnoreCase) == false) _names.Add(entry.Key);

                    continue;
                }

                if (page.Damage != null)
                {
                    _report.Add(name, page.PageID, PageType.Collection, $"The page of collection `{name}` is damaged behind index {page.Indexes.Count}: {page.Damage}");
                    allReadable = false;
                }

                _collections[name] = page;

                if (_names.Contains(name, StringComparer.OrdinalIgnoreCase) == false) _names.Add(name);
            }

            var indexes = new IndexMapV7(_reader, _collections, allReadable,
                (collection, pageID, message) => _report.Add(collection, pageID, PageType.Index, message));

            _documents = new DocumentReaderV7(_reader, indexes, _report);
        }

        /// <summary>
        /// Get the name of a collection from the header and from its page. If they differ, one of them is damaged, or the
        /// link between them. Returns null if the page can belong to another collection.
        /// </summary>
        private string GetName(KeyValuePair<string, uint> entry, PageV7 page, ref string error)
        {
            var entries = _reader.Header.Collections;

            if (IsSameName(entry.Key, page.CollectionName)) return entry.Key;

            if (entries.Count(x => x.Value == entry.Value) > 1 || entries.Any(x => IsSameName(x.Key, page.CollectionName)))
            {
                error = $"page {page.PageID} belongs to collection `{ReportV7.Shorten(page.CollectionName ?? "")}`";
                return null;
            }

            // two entries with the same name: the page tells the right one
            var isAmbiguous = entries.Count(x => IsSameName(x.Key, entry.Key)) > 1;
            var name = IsValidName(entry.Key) && isAmbiguous == false ? entry.Key : page.CollectionName;

            if (IsValidName(name) == false || _collections.ContainsKey(name))
            {
                error = $"the header and page {page.PageID} have no usable name for it";
                return null;
            }

            _report.Add(name, page.PageID, PageType.Collection, $"The header names a collection `{ReportV7.Shorten(entry.Key)}`, but its page {page.PageID} names it `{ReportV7.Shorten(page.CollectionName ?? "")}`. It was copied as `{name}`");

            return name;
        }

        private static bool IsSameName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Names that v4 accepts
        /// </summary>
        private static bool IsValidName(string name) => name != null && Regex.IsMatch(name, @"^[\w-]{1,60}\z");

        private static bool TryCheckIndex(string name, CollectionIndexV7 index, out string error)
        {
            error = null;

            // parsing a long damaged expression would take the time or the stack
            if (index.Expression.Count(x => char.IsLetterOrDigit(x) == false) > MAX_EXPRESSION_SYMBOLS)
            {
                error = "its expression is too complex";
                return false;
            }

            try
            {
                var expression = BsonExpression.Create(index.Expression);

                if (name.IsWord() == false) error = "its name is not valid";
                else if (expression.IsIndexable == false) error = $"`{ReportV7.Shorten(index.Expression)}` cannot be indexed";
                else if (expression.IsScalar == false && index.Unique) error = "an index with many keys for each document cannot be unique";
            }
            catch (Exception ex)
            {
                error = ReportV7.Shorten(ex.Message);
            }

            return error == null;
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    _reader?.Dispose();
                }

                _disposedValue = true; // no external resources
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }
}
