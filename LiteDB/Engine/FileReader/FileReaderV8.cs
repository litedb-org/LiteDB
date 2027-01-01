using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Internal class to read all datafile documents - use only Stream - no cache system. Read log file (read commited transtraction)
    /// </summary>
    internal partial class FileReaderV8 : IFileReader
    {
        private struct PageInfo
        {
            public uint PageID;
            public FileOrigin Origin;
            public PageType PageType;
            public long Position;
            public uint ColID;
        }

        private readonly Dictionary<string, uint> _collections = new Dictionary<string, uint>();
        private readonly Dictionary<string, List<IndexInfo>> _indexes = new Dictionary<string, List<IndexInfo>>();
        private readonly Dictionary<uint, List<uint>> _collectionsDataPages = new Dictionary<uint, List<uint>>();
        private readonly Dictionary<string, BsonValue> _pragmas = new Dictionary<string, BsonValue>
        {
            [Pragmas.USER_VERSION] = 0,
            [Pragmas.CHECKPOINT] = 1000,
            [Pragmas.TIMEOUT] = 60,
            [Pragmas.UTC_DATE] = true,
            [Pragmas.LIMIT_SIZE] = long.MaxValue,
        };

        private Stream _dataStream;
        private Stream _logStream;
        private readonly IDictionary<uint, long> _logIndexMap = new Dictionary<uint, long>();
        private uint _maxPageID; // a file-length based max pageID to be tested

        private bool _disposed;

        /// <summary>The collation of the file that gets the documents.</summary>
        internal Collation Collation { get; set; } = Collation.Default;

        /// <summary>The collation of the file that is read, as far as it is known.</summary>
        internal Collation SourceCollation { get; set; } = Collation.Default;

        private readonly EngineSettings _settings;
        private readonly IList<FileReaderError> _errors;

        public FileReaderV8(EngineSettings settings, IList<FileReaderError> errors)
        {
            _settings = settings;
            _errors = errors;
        }

        /// <summary>
        /// Open data file and log file, read header and collection pages
        /// </summary>
        public void Open()
        {
            this.OpenStreams();

            // Each part repairs what it can by itself: a damaged list of collections must not cost the documents
            this.Load(this.LoadPragmas);
            this.Load(this.LoadDataPages);
            this.Load(this.FindNodesInPrimarySlot);
            if (!_checksums.Enabled || _dataChecksums.Mixed) this.Load(this.CorrectOwners);
            this.Load(this.LoadCollections);
            this.Load(this.LoadIndexes);
        }

        private void Load(Action part)
        {
            try
            {
                part();
            }
            catch (Exception ex)
            {
                this.HandleError(ex, new PageInfo());
            }
        }

        /// <summary>
        /// Without the checksum settings or the log map nothing can be read correctly: a failure stops the rebuild,
        /// which then leaves the original files in place instead of installing an empty database.
        /// </summary>
        private void OpenStreams()
        {
            try
            {
                var dataFactory = _settings.CreateDataFactory();
                var logFactory = _settings.CreateLogFactory();

                // Floor each source independently so partial tails cannot form a page.
                _maxPageID = (uint)(dataFactory.GetLength() / PAGE_SIZE + logFactory.GetLength() / PAGE_SIZE);

                _dataStream = dataFactory.GetStream(true, false);
                if (logFactory.Exists()) _logStream = logFactory.GetStream(false, true);

                this.InitializeChecksums();
                _dataStream.Position = 0;

                if (_logStream != null)
                {
                    _logStream = new ChecksummedWalStream(_logStream, _checksums);
                    if (_checksums.Enabled)
                    {
                        this.LoadChecksummedIndexMap();
                    }
                    else this.LoadIndexMap();
                }
            }
            catch (Exception ex)
            {
                this.Report(ex, new PageInfo());
                throw;
            }
        }

        /// <summary>
        /// Read all pragma values
        /// </summary>
        public IDictionary<string, BsonValue> GetPragmas() => _pragmas;

        /// <summary>
        /// Read all collection based on header page
        /// </summary>
        public IEnumerable<string> GetCollections() => _collections.Keys;

        /// <summary>
        /// Read all indexes from all collection pages (except _id index)
        /// </summary>
        public IEnumerable<IndexInfo> GetIndexes(string collection) => _indexes.ContainsKey(collection) ? _indexes[collection] : new List<IndexInfo>();

        /// <summary>
        /// Read all documents from current collection with NO index use - read direct from free lists
        /// There is no document order
        /// </summary>
        /// <summary>
        /// Load all pragmas from header page
        /// </summary>
        private void LoadPragmas()
        {
            var result = this.ReadPage(0, out var pageInfo);

            if (result.Ok)
            {
                var buffer = result.Value.Buffer;

                this.LoadPragma(Pragmas.USER_VERSION, buffer.ReadInt32(EnginePragmas.P_USER_VERSION), pageInfo);
                this.LoadPragma(Pragmas.CHECKPOINT, buffer.ReadInt32(EnginePragmas.P_CHECKPOINT), pageInfo);
                this.LoadPragma(Pragmas.TIMEOUT, buffer.ReadInt32(EnginePragmas.P_TIMEOUT), pageInfo);
                this.LoadPragma(Pragmas.UTC_DATE, buffer.ReadBool(EnginePragmas.P_UTC_DATE), pageInfo);

                // The first 5.x releases store no limit as zero, as EnginePragmas reads it
                var limit = buffer.ReadInt64(EnginePragmas.P_LIMIT_SIZE);
                if (limit != 0) this.LoadPragma(Pragmas.LIMIT_SIZE, limit, pageInfo);
            }
            else
            {
                this.HandleError(result.Exception, pageInfo);
            }
        }

        /// <summary>
        /// Read all file (and log) to find all data pages (and store groupby colPageID)
        /// </summary>
        private void LoadDataPages()
        {
            var header = this.ReadPage(0, out var pageInfo);

            this.EnsureAnswer(header, pageInfo);

            // LoadPragmas reported a damaged header
            var lastPageID = header.Ok ? header.Value.Buffer.ReadUInt32(HeaderPage.P_LAST_PAGE_ID) : 0; //TOFO: tentar não usar esse valor como referencia (varrer tudo)

            // Pages that a transaction reserved before a crash are in no file. Then the log has pages with higher numbers.
            var logged = _logIndexMap.Keys.Where(x => x > _maxPageID).OrderBy(x => x).ToArray();

            if (lastPageID > _maxPageID && lastPageID > logged.LastOrDefault())
            {
                // The number is damaged, the pages are not: find them by the size of the files
                this.HandleError($"LastPageID {lastPageID} should be less or equals to maxPageID {_maxPageID}", pageInfo);
                lastPageID = 0;
            }

            var missing = 0L;

            for (uint i = 0; i <= _maxPageID; i++)
            {
                // A header that lost the end of the file hides whole pages of documents. A healthy file has only blank
                // preallocated pages there.
                if (!this.LoadPage(i))
                {
                    if (i <= lastPageID) missing++;
                }
                else if (i > lastPageID && lastPageID != 0)
                {
                    this.HandleError($"LastPageID {lastPageID} hides used page {i}", pageInfo);
                    lastPageID = 0;
                }
            }

            if (lastPageID > _maxPageID) missing += lastPageID - _maxPageID - logged.LongCount(x => x <= lastPageID);

            if (missing > 0)
            {
                // The file lost them, or a transaction reserved these pages before a crash
                _hasUnreadablePages = true;
                this.HandleError($"{missing} pages up to LastPageID {lastPageID} are blank or in neither file: if they were ever stored, their content is lost", pageInfo);
            }

            foreach (var pageID in logged)
            {
                // The number of this page can be the damaged one: then an old version of another page is in use
                if (pageID > lastPageID && lastPageID != 0) this.HandleError($"The log has page {pageID} behind LastPageID {lastPageID}: changes of another page can be lost", pageInfo);

                this.LoadPage(pageID);
            }
        }

        /// <summary>Returns false for a page that no writer stored.</summary>
        private bool LoadPage(uint pageID)
        {
            var result = this.ReadPage(pageID, out var pageInfo);

            if (result.Fail)
            {
                this.EnsureAnswer(result, pageInfo);
                if (pageID != 0 && this.IsBlankPage(pageID)) return false;
                _hasUnreadablePages = true;
                this.HandleError(result.Exception, pageInfo);
                return true;
            }

            if (pageID == 0) return true;

            var page = result.Value;

            this.ReportContradictions(page, pageInfo);

            var pages =
                page.PageType == PageType.Collection ? _collectionPages :
                page.PageType == PageType.Data ? _collectionsDataPages :
                page.PageType == PageType.Index ? _collectionsIndexPages :
                page.PageType == PageType.VectorIndex ? _collectionsVectorPages : null;

            if (pages == null) return true;

            if (pages.TryGetValue(page.ColID, out var list))
            {
                list.Add(page.PageID);
            }
            else
            {
                pages[page.ColID] = new List<uint> { page.PageID };
            }

            return true;
        }

        private bool IsBlankPage(uint pageID)
        {
            if (_logIndexMap.ContainsKey(pageID)) return false;

            var position = BasePage.GetPagePosition(pageID);

            if (position + PAGE_SIZE > _dataStream.Length) return true;

            var page = new byte[PAGE_SIZE];

            _dataStream.Position = position;

            return _dataStream.ReadFully(page, 0, PAGE_SIZE) != PAGE_SIZE || page.All(x => x == 0);
        }

        /// <summary>
        /// Load all collections from header OR via all data-pages ColID
        /// </summary>
        private void LoadCollections()
        {
            var header = this.ReadPage(0, out var pageInfo);
            var unnamed = new HashSet<uint>();

            this.EnsureAnswer(header, pageInfo);

            if (header.Ok) this.LoadCollectionList(header.Value.Buffer.Slice(HeaderPage.P_COLLECTIONS, HeaderPage.COLLECTIONS_SIZE), unnamed, pageInfo);

            // The pages tell which collections the list lost
            unnamed.UnionWith(_collectionsDataPages.Where(x => x.Value.Any(this.HasDocumentStart)).Select(x => x.Key));
            unnamed.UnionWith(_collectionPages.Values.SelectMany(x => x));
            unnamed.ExceptWith(_collections.Values);
            unnamed.UnionWith(_collectionsIndexPages.Keys
                .Where(x => !unnamed.Contains(x) && !_collections.ContainsValue(x) && this.HasDocuments(x)).ToArray());

            this.NameCollections(unnamed);
        }

        private void LoadCollectionList(BufferSlice area, HashSet<uint> unnamed, PageInfo pageInfo)
        {
            var failure = HeaderPage.ReadCollectionList(area, out var list);

            foreach (var entry in list)
            {
                // entry.key = collection name
                // entry.value = collection PageID
                var key = entry.Key;

                if (entry.Value.IsInt32 == false)
                {
                    this.HandleError($"ColID of collection '{key}' expect an Int32 but get {entry.Value}", pageInfo);
                    continue;
                }

                var colID = (uint)entry.Value.AsInt32;

                if (!IsCollectionName(key))
                {
                    this.HandleError($"Invalid collection name '{key}'", pageInfo);
                }
                else if (list.Count(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) > 1)
                {
                    // One of the entries is damaged: with this name, documents could get into the wrong collection
                    this.HandleError($"Collection name '{key}' is in the file header more than once, also for page {colID}", pageInfo);
                }
                else if (list.Count(x => x.Value.IsInt32 && x.Value.AsInt32 == entry.Value.AsInt32) > 1)
                {
                    this.HandleError($"Collection page {colID} has more than one name, also '{key}'", pageInfo);
                }
                else
                {
                    _collections[key] = colID;
                    continue;
                }

                unnamed.Add(colID);
            }

            if (failure != null) this.HandleError(failure, pageInfo);
        }

        /// <summary>
        /// Check for the shared v8/v9/v10 page layout (vectors and compact document capabilities)
        /// </summary>
        public static bool IsVersion(byte[] buffer)
        {
            var header = Encoding.UTF8.GetString(buffer, HeaderPage.P_HEADER_INFO, HeaderPage.HEADER_INFO.Length);
            var version = buffer[HeaderPage.P_FILE_VERSION];

            // buffer[0] = 1 when datafile is encrypted (this feature was added in v8 only)
            // all other version has this buffer[0] = 0

            return (header == HeaderPage.HEADER_INFO && (version == HeaderPage.FILE_VERSION || version == HeaderPage.VECTOR_FILE_VERSION || version == HeaderPage.MVCC_FILE_VERSION || version == HeaderPage.COMPACT_FILE_VERSION || version == HeaderPage.INDEX_FILE_VERSION || version == HeaderPage.CHECKSUM_FILE_VERSION)) ||
                buffer[0] == 1;
        }

        /// <summary>
        /// Read page from data/log stream (checks in logIndexMap file/position). Capture any exception here, but don't call HandleError
        /// </summary>
        private Result<BasePage> ReadPage(uint pageID, out PageInfo pageInfo, bool anyPageID = false)
        {
            pageInfo = new PageInfo { PageID = pageID };

            try
            {
                ENSURE(pageID <= _maxPageID || _logIndexMap.ContainsKey(pageID), "PageID: {0} should be less then or equals to maxPageID: {1}", pageID, _maxPageID);

                var pageBuffer = new PageBuffer(new byte[PAGE_SIZE], 0, PAGE_SIZE);
                Stream stream;
                int read;

                // get data from log file or original file
                if (_logIndexMap.TryGetValue(pageID, out pageInfo.Position))
                {
                    pageInfo.Origin = FileOrigin.Log;
                    stream = _logStream;
                }
                else
                {
                    pageInfo.Origin = FileOrigin.Data;
                    pageInfo.Position = BasePage.GetPagePosition(pageID);

                    stream = _dataStream;
                }

                stream.Position = pageInfo.Position;

                read = stream.ReadFully(pageBuffer.Array, pageBuffer.Offset, pageBuffer.Count);
                this.ReadRecoveredHeader(pageBuffer, pageID, pageInfo.Origin);

                ENSURE(read == PAGE_SIZE, "Page position {0} read only than {1} bytes (instead {2})", stream.Position, read, PAGE_SIZE);

                if (_checksums.Enabled && pageInfo.Origin == FileOrigin.Data)
                    _dataChecksums.Validate(pageBuffer, pageInfo.Position, checkPageID: false); // checked below
                var page = new BasePage(pageBuffer);

                pageInfo.ColID = page.ColID;

                // The position and the signature identify the header; without it no page can be found
                ENSURE(page.PageID == pageID || pageID == 0 || anyPageID, "Expect read pageID: {0} but header contains pageID: {1}", pageID, page.PageID);

                return page;
            }
            catch (Exception ex)
            {
                return new Result<BasePage>(null, ex);
            }
        }

        /// <summary>
        /// Handle any error avoiding throw exceptions during process. If exception must stop process (everything that
        /// says nothing about the stored bytes: I/O, access rights, memory), throw exception
        /// Add errors to log and continue reading data file
        /// </summary>
        private void HandleError(Exception ex, PageInfo pageInfo)
        {
            this.Report(ex, pageInfo);

            if (!StorageDamage.IsDamage(ex)) ExceptionDispatchInfo.Capture(ex).Throw();
        }

        /// <summary>Damage of this page is reported elsewhere, but a failure that says nothing about it always stops the rebuild.</summary>
        private void EnsureAnswer(Result<BasePage> page, PageInfo pageInfo)
        {
            if (page.Fail && !StorageDamage.IsDamage(page.Exception)) this.HandleError(page.Exception, pageInfo);
        }

        private void Report(Exception ex, PageInfo pageInfo)
        {
            var collection = _collections.FirstOrDefault(x => x.Value == pageInfo.ColID).Key;

            _errors.Add(new FileReaderError
            {
                Position = pageInfo.Position,
                Origin = pageInfo.Origin,
                PageID = pageInfo.PageID,
                PageType = pageInfo.PageType,
                Collection = collection,
                Message = ex.Message,
                Exception = ex,
            });
        }

        private void HandleError(string message, PageInfo pageInfo) => this.Report(new Exception(message), pageInfo);

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _dataStream?.Dispose();
                _logStream?.Dispose();
                _disposed = true;
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }
    }
}
