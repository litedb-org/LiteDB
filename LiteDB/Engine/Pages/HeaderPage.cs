using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Header page represent first page on datafile. Engine contains a single instance of HeaderPage and all changes
    /// must be synchronized (using lock).
    /// </summary>
    internal partial class HeaderPage : BasePage
    {
        /// <summary>
        /// Header info the validate that datafile is a LiteDB file (27 bytes)
        /// </summary>
        public const string HEADER_INFO = "** This is a LiteDB file **";

        /// <summary>
        /// Datafile specification version
        /// </summary>
        public const byte FILE_VERSION = 8;
        public const byte VECTOR_FILE_VERSION = 9;
        public const byte CHECKSUM_FILE_VERSION = 10;
        public const byte INDEX_FILE_VERSION = 11;
        public const byte COMPACT_FILE_VERSION = 12;
        public const byte MVCC_FILE_VERSION = 13;
        public const byte CURRENT_FILE_VERSION = MVCC_FILE_VERSION;
        private volatile byte _fileVersion;
        public byte FileVersion => _fileVersion;

        internal void EnsureVersion(byte version)
        {
            version = Math.Max(_fileVersion, version);
            _buffer.Write(version, P_FILE_VERSION);
            _fileVersion = version;
        }

        #region Buffer Field Positions

        public const int P_HEADER_INFO = 32;  // 32-58 (27 bytes)
        public const int P_FILE_VERSION = 59; // 59-59 (1 byte)
        public const int P_FREE_EMPTY_PAGE_ID = 60; // 60-63 (4 bytes)
        public const int P_LAST_PAGE_ID = 64; // 64-67 (4 bytes)
        public const int P_CREATION_TIME = 68; // 68-75 (8 bytes)

        // private const int P_PRAGMAS = 76; // 76-190 (115 bytes)
        public const int P_INVALID_DATAFILE_STATE = 191; // 191-191 (1 byte)

        public const int P_COLLECTIONS = 192; // 192-8159 (8064 bytes)
        public const int COLLECTIONS_SIZE = 8000; // 250 blocks with 32 bytes each

        #endregion

        /// <summary>
        /// Get/Set the pageID that start sequence with a complete empty pages (can be used as a new page) [4 bytes]
        /// </summary>
        public uint FreeEmptyPageList { get; set; }

        internal PageAllocationService Allocations { get; } = new PageAllocationService();

        internal VectorRelinkFailures VectorRelinkFailures { get; } = new VectorRelinkFailures();

        /// <summary>
        /// Last created page - Used when there is no free page inside file [4 bytes]
        /// </summary>
        public uint LastPageID { get; set; }

        /// <summary>
        /// DateTime when database was created [8 bytes]
        /// </summary>
        public DateTime CreationTime { get; }

        /// <summary>
        /// Get database pragmas instance class
        /// </summary>
        public EnginePragmas Pragmas { get; set; }

        /// <summary>
        /// All collections names/link pointers are stored inside this document
        /// </summary>
        private BsonDocument _collections;

        /// <summary>
        /// Guards the collection map, and lets a snapshot pair it with a WAL read version. Writers hold lock(header)
        /// across log I/O; readers take only this lock, which a commit holds solely while it republishes the map.
        /// </summary>
        public object PublicationLock { get; } = new object();

        /// <summary>
        /// Check if collections was changed
        /// </summary>
        private bool _isCollectionsChanged = false;

        /// <summary>
        /// Create new Header Page
        /// </summary>
        public HeaderPage(PageBuffer buffer, uint pageID)
            : base(buffer, 0, PageType.Header)
        {
            // initialize page version
            this.CreationTime = DateTime.UtcNow;
            this.FreeEmptyPageList = uint.MaxValue;
            this.LastPageID = 0;

            // initialize pragmas
            this.Pragmas = new EnginePragmas(this);

            // New comparer ordering requires a downgrade barrier even without vectors.
            _buffer.Write(HEADER_INFO, P_HEADER_INFO);
            this.EnsureVersion(INDEX_FILE_VERSION);
            _buffer.Write(this.CreationTime, P_CREATION_TIME);

            // initialize collections
            _collections = new BsonDocument();
        }

        /// <summary>
        /// Load HeaderPage from buffer page
        /// </summary>
        public HeaderPage(PageBuffer buffer)
            : base(buffer)
        {
            this.CreationTime = this.LoadPage();
        }

        /// <summary>
        /// Load page content based on page buffer
        /// </summary>
        private DateTime LoadPage()
        {
            // check database file format
            var info = _buffer.ReadString(P_HEADER_INFO, HEADER_INFO.Length);
            var ver = _buffer[P_FILE_VERSION];

            if (string.CompareOrdinal(info, HEADER_INFO) != 0)
            {
                throw LiteException.InvalidDatabase();
            }

            if (ver != FILE_VERSION && ver != VECTOR_FILE_VERSION && ver != MVCC_FILE_VERSION && ver != COMPACT_FILE_VERSION && ver != INDEX_FILE_VERSION && ver != CHECKSUM_FILE_VERSION) throw LiteException.UnsupportedFileVersion(ver);
            _fileVersion = Math.Max(_fileVersion, ver); // Loading must not mutate a readable page.

            // CreateTime is readonly
            var creationTime = _buffer.ReadDateTime(P_CREATION_TIME);
            this.FreeEmptyPageList = _buffer.ReadUInt32(P_FREE_EMPTY_PAGE_ID);
            this.LastPageID = _buffer.ReadUInt32(P_LAST_PAGE_ID);

            // initialize engine pragmas
            this.Pragmas = new EnginePragmas(_buffer, this);

            if (this.PageID != 0 || this.PageType != PageType.Header)
            {
                throw this.RecoverableDamage(LiteException.InvalidDatafileState($"the file header is stored as {this.PageType} page {this.PageID}"));
            }

            // create new buffer area to store BsonDocument collections
            var area = _buffer.Slice(P_COLLECTIONS, COLLECTIONS_SIZE);

            var collections = this.ReadCollections(area);
            using (UninterruptedLock.Enter(this.PublicationLock))
            {
                _collections = collections;
                _collectionsShared = false;
            }

            _isCollectionsChanged = false;

            return creationTime;
        }

        /// <summary>
        /// The list is all zero until the first collection is created. A zero length before other bytes hides collections.
        /// </summary>
        private static bool IsUnusedCollectionList(BufferSlice area) => area[0] == 0 && area.All(0);

        /// <summary>
        /// Read every entry of the collection list, including repeated names, up to the first damaged one. Returns its error.
        /// </summary>
        internal static Exception ReadCollectionList(BufferSlice area, out List<KeyValuePair<string, BsonValue>> list)
        {
            list = new List<KeyValuePair<string, BsonValue>>();

            if (IsUnusedCollectionList(area)) return null;

            try
            {
                using (var reader = new BufferReader(area))
                {
                    var length = reader.ReadInt32();
                    ENSURE(length >= 5 && length <= COLLECTIONS_SIZE, "the length of the list is {0}", length);

                    while (reader.Position < length - 1)
                    {
                        var value = BsonElementReader.Read(reader, null, false, out var name, 1, length - 1);
                        list.Add(new KeyValuePair<string, BsonValue>(name, value));
                    }

                    ENSURE(reader.Position == length - 1 && reader.ReadByte() == 0, "the list has no end");
                }

                return null;
            }
            catch (Exception ex) when (ex is LiteException || StorageDamage.IsDecodeFailure(ex))
            {
                return ex;
            }
        }

        /// <summary>
        /// Exception.Data key on header damage that a rebuild repairs: the collation, or an empty string when it is the
        /// damaged part. A rebuild finds the collections without the header, but the collation is stored nowhere else.
        /// </summary>
        internal const string CollationDataKey = "LiteDB.Header.Collation";

        private BsonDocument ReadCollections(BufferSlice area)
        {
            var failure = ReadCollectionList(area, out var list);
            var collections = new BsonDocument();
            var pages = new HashSet<int>();

            foreach (var collection in list)
            {
                if (failure != null) break;

                // Every collection has its own name and page. No page (-1) reads as no such collection.
                if (!collection.Value.IsInt32 || collection.Value.AsInt32 == -1 || !pages.Add(collection.Value.AsInt32) || collections.ContainsKey(collection.Key))
                {
                    failure = LiteException.InvalidDatafileState($"collection '{collection.Key}' has no page of its own");
                }

                collections[collection.Key] = collection.Value;
            }

            if (failure != null) throw this.RecoverableDamage(StorageDamage.Report(failure, "collection list in the file header"));

            return collections;
        }

        private LiteException RecoverableDamage(LiteException damage) => RecoverableDamage(damage, this.Pragmas.Collation);

        internal static LiteException RecoverableDamage(LiteException damage, Collation collation)
        {
            damage.Data[CollationDataKey] = collation?.ToString() ?? string.Empty;
            return damage;
        }

        /// <summary>
        /// The first byte of an encrypted file is 1, and so is the one of a header with a damaged page ID.
        /// </summary>
        internal static void EnsureNotEncrypted(BufferSlice header)
        {
            if (header[0] == 1 && string.CompareOrdinal(header.ReadString(P_HEADER_INFO, HEADER_INFO.Length), HEADER_INFO) != 0)
            {
                throw new LiteException(LiteException.INVALID_PASSWORD, "This data file is encrypted and needs a password to open");
            }
        }

        public override PageBuffer UpdateBuffer()
        {
            _buffer.Write(_fileVersion, P_FILE_VERSION);
            _buffer.Write(this.FreeEmptyPageList, P_FREE_EMPTY_PAGE_ID);
            _buffer.Write(this.LastPageID, P_LAST_PAGE_ID);

            // update engine pragmas
            this.Pragmas.UpdateBuffer(_buffer);

            // update collection only if needed
            if (_isCollectionsChanged)
            {
                var area = _buffer.Slice(P_COLLECTIONS, COLLECTIONS_SIZE);

                using (var w = new BufferWriter(area))
                {
                    w.WriteDocument(_collections, true);
                }

                _isCollectionsChanged = false;
            }

            return base.UpdateBuffer();
        }

        /// <summary>
        /// Create a save point before do any change on header page (execute UpdateBuffer())
        /// </summary>
        public PageBuffer Savepoint()
        {
            this.UpdateBuffer();

            var savepoint = new PageBuffer(new byte[PAGE_SIZE], 0, 0);

            System.Buffer.BlockCopy(_buffer.Array, _buffer.Offset, savepoint.Array, savepoint.Offset, PAGE_SIZE);

            return savepoint;
        }

        /// <summary>
        /// Restore savepoint content and override on page. Must run in lock(_header)
        /// </summary>
        public void Restore(PageBuffer savepoint)
        {
            System.Buffer.BlockCopy(savepoint.Array, savepoint.Offset, _buffer.Array, _buffer.Offset, PAGE_SIZE);

            this.LoadPage();
            this.EnsureVersion(_fileVersion); // Restore owns this buffer; preserve a durable promotion.
        }

        /// <summary>
        /// Get collection PageID - return uint.MaxValue if not exists
        /// </summary>
        public uint GetCollectionPageID(string collection)
        {
            using (UninterruptedLock.Enter(this.PublicationLock))
            {
                return GetCollectionPageID(_collections, collection);
            }
        }

        internal static uint GetCollectionPageID(BsonDocument collections, string collection) =>
            collections.TryGetValue(collection, out var pageID) ? (uint)pageID.AsInt32 : uint.MaxValue;

        /// <summary>
        /// Get a snapshot of all collections with pageID, without holding the header lock during enumeration.
        /// </summary>
        public IEnumerable<KeyValuePair<string, uint>> GetCollections()
        {
            using (UninterruptedLock.Enter(this.PublicationLock))
            {
                return _collections.GetElements()
                    .Select(el => new KeyValuePair<string, uint>(el.Key, (uint)el.Value.AsInt32)).ToArray();
            }
        }

        /// <summary>
        /// Insert new collection in header
        /// </summary>
        public void InsertCollection(string name, uint pageID)
        {
            using (UninterruptedLock.Enter(this.PublicationLock)) this.ChangeCollections()[name] = (int)pageID;

            _isCollectionsChanged = true;
        }

        /// <summary>
        /// Remove existing collection reference in header
        /// </summary>
        public void DeleteCollection(string name)
        {
            using (UninterruptedLock.Enter(this.PublicationLock)) this.ChangeCollections().Remove(name);

            _isCollectionsChanged = true;
        }

        /// <summary>
        /// Rename collection with new name
        /// </summary>
        public void RenameCollection(string oldName, string newName)
        {
            using (UninterruptedLock.Enter(this.PublicationLock))
            {
                var collections = this.ChangeCollections();
                var pageID = collections[oldName];

                collections.Remove(oldName);

                collections.Add(newName, pageID);
            }

            _isCollectionsChanged = true;
        }

        /// <summary>
        /// Get how many bytes are available in collection to store new collections
        /// </summary>
        public int GetAvailableCollectionSpace()
        {
            using (UninterruptedLock.Enter(this.PublicationLock))
            {
                return COLLECTIONS_SIZE - _collections.GetBytesCount(true) -
                    1 - // for int32 type (0x10)
                    1 - // for new CString ('\0')
                    4 - // for PageID (int32)
                    8; // reserved
            }
        }
    }
}
