using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LiteDB.Engine
{
    /// <summary>
    /// Internal class to read old LiteDB v4 database version (datafile v7 structure).
    /// Damage never stops the reader: it returns every document it can reach and adds an error for each one it cannot.
    /// Only an unreadable header, a wrong password and I/O errors are thrown.
    /// </summary>
    internal class FileReaderV7 : IFileReader
    {
        private readonly EngineSettings _settings;
        private readonly IList<FileReaderError> _errors;

        private PageReaderV7 _reader;
        private IndexMapV7 _indexes;
        private DataReaderV7 _data;

        // new name of each collection by its name in the header
        private Dictionary<string, string> _names;

        // by new name, like every collection name outside of LoadCollections
        private readonly Dictionary<string, PageV7> _collections = new Dictionary<string, PageV7>(StringComparer.OrdinalIgnoreCase);

        // data blocks that were returned as document or reported as lost
        private readonly BlockSetV7 _accounted = new BlockSetV7();

        private readonly HashSet<uint> _damagedPages = new HashSet<uint>();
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
            _errors = errors;
        }

        public void Open()
        {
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
            foreach (var collection in _names.Values)
            {
                yield return collection;
            }

            // the caller has read all documents, so what is left has no collection
            if (_names.Values.All(_finished.Contains)) this.ReportUnreachable();
        }

        /// <summary>
        /// Read all indexes from all collection pages (except _id index)
        /// </summary>
        public IEnumerable<IndexInfo> GetIndexes(string collection)
        {
            if (_collections.TryGetValue(collection, out var page) == false) yield break;

            var indexes = page.Indexes.Where(x => x.Slot > 0).ToList();
            var names = NamesV7.GetIndexes(indexes.Select(x => x.Name).ToList());

            for (var i = 0; i < indexes.Count; i++)
            {
                var index = indexes[i];
                var name = names[i];

                if (TryTranslate(index.Expression, out var expression, out var error) == false)
                {
                    this.Report(collection, page.PageID, PageType.Collection, $"Index `{index.Name}` of collection `{collection}` was not created: {error}");
                    continue;
                }

                if (name != NamesV7.CleanIndex(index.Name))
                {
                    var message = $"Index `{index.Name}` of collection `{collection}` was imported with the name `{name}`";

                    this.Report(collection, page.PageID, PageType.Collection, message, LiteException.InvalidIndexName(index.Name, collection, "it is not valid or belongs to another index in this version"));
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
        /// Get all documents of a collection: those that its _id index names, and if some are missing
        /// there, those that its other indexes still name. Documents come in the order of the _id index, as v4 lists
        /// them: the upgrade keeps the first of several documents with an equal _id (see <see cref="RebuildDuplicates"/>).
        /// </summary>
        public IEnumerable<BsonDocument> GetDocuments(string collection)
        {
            if (_collections.TryGetValue(collection, out var page))
            {
                var returned = new BlockSetV7();
                var count = 0L;

                foreach (var node in this.ReadNodesInOrder(_indexes.GetPrimaryPages(collection), page.Indexes[0].Head))
                {
                    var doc = this.ReadDocument(collection, node, true, returned);

                    if (doc == null) continue;

                    count++;
                    yield return doc;
                }

                // v4 counts the documents of each collection
                if (count != page.DocumentCount)
                {
                    foreach (var node in this.ReadNodes(_indexes.GetSecondaryPages(collection)))
                    {
                        if (_indexes.IsReferenced(node.DataBlock)) continue;

                        var doc = this.ReadDocument(collection, node, false, returned);

                        if (doc != null) yield return doc;
                    }
                }
            }

            _finished.Add(collection);
        }

        /// <summary>
        /// Read all index entries that have a document (the first and the last entry of an index have none)
        /// </summary>
        private IEnumerable<IndexNodeV7> ReadNodes(IEnumerable<uint> indexPages)
        {
            foreach (var pageID in indexPages)
            {
                foreach (var node in _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _).Nodes)
                {
                    if (node.DataBlock.IsEmpty == false) yield return node;
                }
            }
        }

        /// <summary>
        /// Read the same entries as ReadNodes: first along the linked list of the index, which is the order v4 uses,
        /// then those that a damaged list does not reach.
        /// </summary>
        private IEnumerable<IndexNodeV7> ReadNodesInOrder(IEnumerable<uint> indexPages, AddressV7 head)
        {
            var pages = indexPages.ToList();
            var allowed = new HashSet<uint>(pages);
            var visited = new BlockSetV7();
            var address = head;
            PageV7 page = null;

            // a damaged list can have a loop or lead into another index
            while (allowed.Contains(address.PageID))
            {
                if (page?.PageID != address.PageID) page = _reader.ReadPage(address.PageID, PageV7.TYPE_INDEX, out _);

                var node = page.FindNode(address.Index);

                if (node == null || visited.Add(address) == false) break;
                if (node.DataBlock.IsEmpty == false) yield return node;

                address = node.Next[0];
            }

            foreach (var pageID in pages)
            {
                page = _reader.ReadPage(pageID, PageV7.TYPE_INDEX, out _);

                foreach (var node in page.Nodes)
                {
                    // on a damaged page two entries can have the same address: only the first was visited
                    var done = visited.Contains(node.Position) && page.FindNode(node.Position.Index) == node;

                    if (done == false && node.DataBlock.IsEmpty == false) yield return node;
                }
            }
        }

        private void LoadCollections()
        {
            var header = _reader.Header;
            var allReadable = header.Damage == null;

            if (header.Damage != null)
            {
                this.Report(null, 0, PageType.Header, $"The list of collections is damaged behind entry {header.Collections.Count}: {header.Damage}");
            }

            if (_reader.FilePages < _reader.ExpectedPages)
            {
                this.Report(null, 0, PageType.Header, $"The file is truncated: it has {_reader.FilePages} of {_reader.ExpectedPages} pages");
            }

            _names = NamesV7.GetCollections(header.Collections.Keys);

            foreach (var collection in header.Collections)
            {
                var name = _names[collection.Key];

                if (name != collection.Key)
                {
                    this.Report(name, collection.Value, PageType.Collection, $"Collection `{collection.Key}` was imported with the name `{name}`",
                        LiteException.InvalidCollectionName(collection.Key, "it is not valid in this version"));
                }

                var page = _reader.ReadPage(collection.Value, PageV7.TYPE_COLLECTION, out var error);

                // two names cannot share a page: the wrong one would get the documents of the other
                if (page != null && string.Equals(page.CollectionName, collection.Key, StringComparison.OrdinalIgnoreCase) == false)
                {
                    error = $"page {page.PageID} belongs to collection `{page.CollectionName}`";
                    page = null;
                }

                if (page == null)
                {
                    this.Report(name, collection.Value, PageType.Collection, $"Collection `{collection.Key}` cannot be read: {error}");
                    allReadable = false;
                    continue;
                }

                if (page.Damage != null)
                {
                    this.Report(name, page.PageID, PageType.Collection, $"The page of collection `{collection.Key}` is damaged behind index {page.Indexes.Count}: {page.Damage}");
                    allReadable = false;
                }

                _collections[name] = page;
            }

            _data = new DataReaderV7(_reader);

            _indexes = new IndexMapV7(_reader, _collections, allReadable,
                (collection, pageID, message) => this.Report(collection, pageID, PageType.Index, message));
        }

        /// <summary>
        /// Read the document of an index entry. Returns null if there is none to return, after reporting why.
        /// </summary>
        private BsonDocument ReadDocument(string collection, IndexNodeV7 node, bool primary, BlockSetV7 returned)
        {
            var address = node.DataBlock;

            if (returned.Contains(address)) return null;

            var page = _reader.ReadPage(address.PageID, PageV7.TYPE_DATA, out var error);
            var block = page?.FindBlock(address.Index);

            if (block == null)
            {
                // several entries of the other indexes can name the same document
                if (primary == false) returned.Add(address);

                this.ReportDamagedPage(collection, page);
                this.Report(collection, address.PageID, PageType.Data, $"The document of {Describe(node, primary)} was not found at {address}: {error ?? "there is no such data block"}");
                return null;
            }

            try
            {
                var doc = BsonSerializer.Deserialize(_data.Read(block, message => this.Report(collection, address.PageID, PageType.Data, message)));
                var id = doc["_id"];

                // Another entry or another data block may own this content. The key tells which one is right.
                if ((primary == false || IsSameKey(node.ReadKey(), id) == false) &&
                    (_indexes.IsContested(address) || _data.IsShared(block)))
                {
                    this.Report(collection, node.Position.PageID, PageType.Index, $"The document of {Describe(node, primary)} was not found: the entry leads to the document with _id {id}");
                    return null;
                }

                if (id.IsNull || id.IsMinValue || id.IsMaxValue) throw LiteException.InvalidDataType("_id", id);

                // change _id PK in _chunks collection
                if (collection == "_chunks") doc["_id"] = ConvertChunkId(id);

                returned.Add(address);
                _accounted.Add(address);

                return doc;
            }
            catch (Exception ex) when (ex is IOException == false && ex is OutOfMemoryException == false)
            {
                returned.Add(address);
                _accounted.Add(address);
                this.Report(collection, address.PageID, PageType.Data, $"The document of {Describe(node, primary)} at {address} cannot be read: {ex.Message}", ex);
                return null;
            }
        }

        private static BsonValue ConvertChunkId(BsonValue id)
        {
            var parts = id.AsString.Split('\\');

            if (parts.Length < 2 || !int.TryParse(parts[1], out var n)) throw LiteException.InvalidFormat("_id");

            return new BsonDocument
            {
                ["f"] = parts[0],
                ["n"] = n
            };
        }

        /// <summary>
        /// Report each document in the file that was neither returned nor reported. Its collection is unknown,
        /// because v7 data pages do not name it.
        /// </summary>
        private void ReportUnreachable()
        {
            for (uint pageID = 1; pageID < _reader.UsedPages; pageID++)
            {
                var page = _reader.ReadPage(pageID, out var error);

                if (page == null)
                {
                    // v4 reserves page 1 for its file locks and never writes a page there
                    if (pageID != 1 && _damagedPages.Add(pageID)) this.Report(null, pageID, PageType.Empty, $"Page {pageID} cannot be read: {error}");
                    continue;
                }

                if (page.PageType != PageV7.TYPE_DATA) continue;

                this.ReportDamagedPage(null, page);

                foreach (var block in page.Blocks.Where(x => _accounted.Add(x.Position)))
                {
                    this.Report(null, pageID, PageType.Data, $"The document at {block.Position} was not copied: no readable index leads to it, so its collection is unknown");
                }
            }
        }

        private void ReportDamagedPage(string collection, PageV7 page)
        {
            if (page?.Damage == null || _damagedPages.Add(page.PageID) == false) return;

            this.Report(collection, page.PageID, PageType.Data, $"Data page {page.PageID} is damaged behind document {page.Blocks.Count} of {page.ItemCount}: {page.Damage}");
        }

        private static bool TryTranslate(string source, out string expression, out string error)
        {
            expression = null;
            error = null;

            try
            {
                expression = ExpressionV7.Translate(source);

                var created = BsonExpression.Create(expression);

                // the file stores the formatted source, which loses the meaning of a few expressions (`$.a - -1`)
                if (created.IsIndexable == false || BsonExpression.Create(created.Source).Source != created.Source) error = $"`{source}` cannot be indexed";
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            return error == null;
        }

        private static bool IsSameKey(BsonValue key, BsonValue id)
        {
            if (key == null) return false;

            // the index stores ticks, the document stores milliseconds
            if (key.IsDateTime && id.IsDateTime)
            {
                return key.AsDateTime.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond ==
                    id.AsDateTime.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond;
            }

            return key.Type == id.Type && key.CompareTo(id, Collation.Binary) == 0;
        }

        private static string Describe(IndexNodeV7 node, bool primary)
        {
            var key = node.ReadKey();

            return $"index entry {node.Position}" + (key == null ? " (unreadable key)" : primary ? $" (_id {key})" : $" (key {key})");
        }

        private void Report(string collection, uint pageID, PageType pageType, string message, Exception exception = null)
        {
            _errors.Add(new FileReaderError
            {
                Origin = FileOrigin.Data,
                Position = (long)pageID * PageV7.PAGE_SIZE,
                PageID = pageID,
                PageType = pageType,
                Collection = collection,
                Message = message,
                Exception = exception ?? PageV7.Damaged(message)
            });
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
