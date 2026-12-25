using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace LiteDB.Engine
{
    /// <summary>
    /// Internal class to read old LiteDB v4 database version (datafile v7 structure).
    /// Damage never stops the reader: it returns every document it can reach and adds an error for each one that its data
    /// page or an index entry still names. If both are lost, only the count of the collection tells that it is missing.
    /// It throws for an unreadable header, a wrong password, a journal of v3, a healthy document over the size limit, and I/O
    /// errors.
    /// </summary>
    internal class FileReaderV7 : IFileReader
    {
        private const int MAX_EXPRESSION_SYMBOLS = 300;

        // of v4, for the names and pages of all collections in the header
        private const int MAX_COLLECTIONS_SIZE = 3000;

        private readonly EngineSettings _settings;
        private readonly ReportV7 _report;

        private PageReaderV7 _reader;
        private DocumentReaderV7 _documents;

        // collections with a readable page, by their v4 name
        private readonly Dictionary<string, PageV7> _collections = new Dictionary<string, PageV7>(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _pageNames;

        // v4 names of all collections, also of those that lost their page
        private readonly List<string> _names = new List<string>();

        // v4 name of each collection by the name it gets in the new file
        private readonly Dictionary<string, string> _sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _finished = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private bool _isComplete;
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
        /// Read all collection based on header page, with the names they get in the new file
        /// </summary>
        public IEnumerable<string> GetCollections()
        {
            foreach (var collection in _sources.Keys)
            {
                yield return collection;
            }

            // the caller has read all documents, so what is left has no collection
            if (_names.All(_finished.Contains) == false) yield break;

            // a file without collections is complete each time
            if (_isComplete) yield break;

            _isComplete = true;
            _documents.ReportUnreachable();
            _report.Complete();
        }

        /// <summary>
        /// Read all indexes from all collection pages (except _id index)
        /// </summary>
        public IEnumerable<IndexInfo> GetIndexes(string collection)
        {
            if (_sources.TryGetValue(collection, out var source) == false || _collections.TryGetValue(source, out var page) == false) yield break;

            var indexes = page.Indexes.Where(x => x.Slot > 0).ToList();
            var names = NamesV7.GetIndexes(indexes.Select(x => x.Name).ToList());

            for (var i = 0; i < indexes.Count; i++)
            {
                var index = indexes[i];
                var name = names[i];

                if (TryTranslate(index.Expression, out var expression, out var error) == false)
                {
                    _report.Add(source, page.PageID, PageType.Collection, $"Index `{ReportV7.Shorten(index.Name)}` of collection `{collection}` was not created: {error}");
                    continue;
                }

                if (name != index.Name && name != NamesV7.CleanIndex(index.Name))
                {
                    _report.Add(source, page.PageID, PageType.Collection, $"Index `{ReportV7.Shorten(index.Name)}` of collection `{collection}` has the name `{name}` in this version",
                        LiteException.InvalidIndexName(ReportV7.Shorten(index.Name), collection, "it is not valid or belongs to another index in this version"));
                }

                yield return new IndexInfo
                {
                    Collection = collection,
                    Name = name,
                    Expression = expression,
                    Unique = index.Unique
                };
            }
        }

        /// <summary>
        /// Get all documents that any index of a collection still names, or that certainly belong to it
        /// </summary>
        public IEnumerable<BsonDocument> GetDocuments(string collection)
        {
            if (_sources.TryGetValue(collection, out var source) == false) yield break;

            if (_collections.TryGetValue(source, out var page))
            {
                foreach (var doc in _documents.Read(source, page.DocumentCount)) yield return doc;
            }

            _finished.Add(source);
        }

        /// <summary>
        /// Get the original of the document that was returned last, if it lost a field, or null
        /// </summary>
        public ContentV7 GetOriginal(BsonDocument doc) => ReferenceEquals(_documents.LastWithLostField?.Document, doc) ? _documents.LastWithLostField : null;

        /// <summary>
        /// LiteDB v3 keeps the original pages of an unfinished write in a second file, and restores them when it opens
        /// the database. Only v3 can tell whether they still belong to the file, so refuse to guess.
        /// </summary>
        private void CheckJournalFile()
        {
            if (string.IsNullOrEmpty(_settings.Filename) || _settings.DataStream != null) return;

            var journal = new FileInfo(FileHelper.GetSuffixFile(_settings.Filename, "-journal", false));

            if (journal.Exists == false || journal.Length < PageV7.PAGE_SIZE) return;

            // a database can have this name as well
            if (IsJournal(journal) == false) return;

            throw new LiteException(LiteException.INVALID_DATAFILE_STATE, $"The journal file '{journal.FullName}' shows that LiteDB v3 did not finish a write to this database. Open the database once with LiteDB v3, which repairs it, and then upgrade it. If the database was used after the date of the journal file, move the journal file to another folder instead.");
        }

        /// <summary>
        /// A v3 journal has copies of pages in any order, but never of page 1, which v3 does not write
        /// </summary>
        private static bool IsJournal(FileInfo file)
        {
            var buffer = new byte[PageV7.PAGE_SIZE * 2];

            using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                stream.ReadRequired(buffer, 0, PageV7.PAGE_SIZE);

                if (file.Length >= buffer.Length) stream.ReadRequired(buffer, PageV7.PAGE_SIZE, PageV7.PAGE_SIZE);
            }

            var pageID = BitConverter.ToUInt32(buffer, 0);
            var pageType = buffer[4];

            // the first two pages of a v7 database are its header and the empty page 1
            if (pageID == 0) return IsVersion(buffer) && (file.Length < buffer.Length || buffer.Skip(PageV7.PAGE_SIZE).Any(x => x != 0));

            return pageID != 1 && pageType <= PageV7.TYPE_EXTEND;
        }

        private void LoadCollections()
        {
            var header = _reader.Header;
            var allReadable = header.Damage == null;

            _reader.OnMisnamed = page => _report.Add(null, page.PageID, GetPageType(page), $"Page {page.PageID} names itself {page.NamedPageID}" + (page.IsAmbiguous && page.PageType >= PageV7.TYPE_DATA ?
                ", which exists as well. It can be an old copy of that page. Then the documents that were read from it belong to another collection" :
                ". Its content is used only where something else confirms it"));

            _reader.OnRepaired = (page, message) => _report.Add(null, page.PageID, GetPageType(page), message);

            if (_reader.HeaderType != PageV7.TYPE_HEADER)
            {
                _report.Add(null, 0, PageType.Header, $"Page 0 was repaired: its type is {_reader.HeaderType}, but its content is that of type {PageV7.TYPE_HEADER}");
            }

            if (header.Damage != null)
            {
                _report.Add(null, 0, PageType.Header, $"The list of collections is damaged behind entry {header.Collections.Count}: {header.Damage}");
            }

            if (_reader.FilePages < _reader.ExpectedPages)
            {
                _report.Add(null, 0, PageType.Header, $"The file is truncated: it has {_reader.FilePages} of {_reader.ExpectedPages} pages");
            }

            var failed = new List<KeyValuePair<string, uint>>();

            foreach (var entry in header.Collections)
            {
                var page = _reader.ReadPage(entry.Value, PageV7.TYPE_COLLECTION, out var error);
                var name = page == null ? null : this.GetName(entry, page, ref error);

                if (name == null)
                {
                    _report.Add(entry.Key, entry.Value, PageType.Collection, $"Collection `{ReportV7.Shorten(entry.Key)}` cannot be read: {error}");
                    failed.Add(entry);
                    continue;
                }

                if (page.Damage != null)
                {
                    _report.Add(name, page.PageID, PageType.Collection, $"The page of collection `{name}` is damaged: {page.Damage}. Indexes read: {page.Indexes.Count}");
                    allReadable = false;
                }

                this.AddCollection(name, page);
            }

            if (failed.Count > 0 || header.Damage != null) this.FindLostCollections(failed);

            if (failed.Count > 0) allReadable = false;

            // an entry with a damaged name is no reason to create a collection
            foreach (var name in failed.Select(x => x.Key).Where(IsValidName))
            {
                if (_names.Contains(name, StringComparer.OrdinalIgnoreCase) == false) _names.Add(name);
            }

            this.RenameCollections();

            var indexes = new IndexMapV7(_reader, _collections, allReadable,
                (collection, pageID, message) => _report.Add(collection, pageID, PageType.Index, message));

            _documents = new DocumentReaderV7(_reader, indexes, _report, allReadable == false);
        }

        private void AddCollection(string name, PageV7 page)
        {
            _collections[name] = page;

            if (_names.Contains(name, StringComparer.OrdinalIgnoreCase) == false) _names.Add(name);
        }

        /// <summary>
        /// Search the pages of collections whose header entry is damaged. A collection page has its own name, and v4
        /// overwrites the page when it drops a collection.
        /// </summary>
        /// <param name="failed">Header entries without a page. An entry is removed when its page is found.</param>
        private void FindLostCollections(List<KeyValuePair<string, uint>> failed)
        {
            var used = new HashSet<uint>(_collections.Values.Select(x => x.PageID));

            // the header of v4 has room for less, but the names in it can be damaged
            var space = MAX_COLLECTIONS_SIZE - _names.Sum(GetHeaderSize);

            // page 1 is reserved for the file locks of v4
            for (uint pageID = 2; pageID < _reader.UsedPages; pageID++)
            {
                var page = _reader.ReadPage(pageID, out _);

                if (page.PageType != PageV7.TYPE_COLLECTION || page.IsMisnamed || page.Damage != null || used.Contains(pageID)) continue;

                var name = page.CollectionName;

                if (IsValidName(name) == false || _collections.ContainsKey(name)) continue;

                space -= GetHeaderSize(name);

                if (space < 0)
                {
                    _report.Add(null, pageID, PageType.Collection, $"The page {pageID} of a collection `{name}` was found, but not its entry in the header, which has no room for more collections. It was not read");
                    return;
                }

                var entry = failed.FindIndex(x => IsSameName(x.Key, name));

                // the name in the entry can be damaged as well
                if (entry < 0 && failed.Count == 0 && _reader.Header.Damage == null) return;
                if (entry >= 0) failed.RemoveAt(entry);

                _report.Add(name, pageID, PageType.Collection, $"Collection `{name}` was read, because its page {pageID} was found, although no intact entry of the header leads to it");

                this.AddCollection(name, page);
            }
        }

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

            if (IsSameName(entry.Key, page.CollectionName)) return entry.Key;

            if (entries.Count(x => x.Value == entry.Value) > 1 || entries.Any(x => IsSameName(x.Key, page.CollectionName)))
            {
                error = $"page {page.PageID} belongs to collection `{ReportV7.Shorten(page.CollectionName ?? "")}`";
                return null;
            }

            // two entries with the same name: the page tells the right one
            var isAmbiguous = entries.Count(x => IsSameName(x.Key, entry.Key)) > 1;

            // the collection of this name has its own page, so the link between them is damaged
            if (isAmbiguous == false && this.GetPageNames().Contains(entry.Key))
            {
                error = $"page {page.PageID} belongs to collection `{ReportV7.Shorten(page.CollectionName ?? "")}`";
                return null;
            }

            // of two names, a damaged one is more likely to break the rules of this version
            var isUsable = IsValidName(entry.Key) && isAmbiguous == false && (entry.Key.IsWord() || IsValidName(page.CollectionName) == false || page.CollectionName.IsWord() == false);
            var name = isUsable ? entry.Key : page.CollectionName;

            if (IsValidName(name) == false || _collections.ContainsKey(name))
            {
                error = $"the header and page {page.PageID} have no usable name for it";
                return null;
            }

            _report.Add(name, page.PageID, PageType.Collection, $"The header names a collection `{ReportV7.Shorten(entry.Key)}`, but its page {page.PageID} names it `{ReportV7.Shorten(page.CollectionName ?? "")}`. It was copied as `{name}`");

            return name;
        }

        /// <summary>
        /// Get the names of all collection pages of the file. Needed only if the header is damaged.
        /// </summary>
        private HashSet<string> GetPageNames()
        {
            if (_pageNames != null) return _pageNames;

            _pageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (uint pageID = 2; pageID < _reader.UsedPages; pageID++)
            {
                var page = _reader.ReadPage(pageID, out _);

                if (page.PageType == PageV7.TYPE_COLLECTION && page.IsMisnamed == false && page.Damage == null) _pageNames.Add(page.CollectionName);
            }

            return _pageNames;
        }

        // the current version has no extend pages
        private static PageType GetPageType(PageV7 page) => page.PageType == PageV7.TYPE_EXTEND ? PageType.Data : (PageType)page.PageType;

        private static int GetHeaderSize(string name) => Encoding.UTF8.GetByteCount(name) + 8;

        private static bool IsSameName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Names that v4 accepts
        /// </summary>
        private static bool IsValidName(string name) => name != null && Regex.IsMatch(name, @"^[\w-]{1,60}\z");

        private static bool TryTranslate(string source, out string expression, out string error)
        {
            expression = null;
            error = null;

            // parsing a long damaged expression would take the time or the stack
            if (source.Count(x => char.IsLetterOrDigit(x) == false) > MAX_EXPRESSION_SYMBOLS)
            {
                error = "its expression is too complex";
                return false;
            }

            try
            {
                expression = ExpressionV7.Translate(source);

                // a hostile file could make these run for minutes or fill the memory
                error = ExpressionGuardV7.FindReasonAgainst(expression);

                if (error != null) return false;

                var created = BsonExpression.Create(expression);

                // the file stores the formatted source, which loses the meaning of a few expressions (`$.a - -1`)
                if (created.IsIndexable == false || BsonExpression.Create(created.Source).Source != created.Source) error = $"`{ReportV7.Shorten(source)}` cannot be indexed";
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
