using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using LiteDB.Engine;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// The LiteDB database. Used for create a LiteDB instance and use all storage resources. It's the database connection
    /// </summary>
    public partial class LiteDatabase : ILiteDatabase
    {
        #region Properties

        private readonly ILiteEngine _engine;
        private readonly LiteDatabaseContext _context;
        private readonly bool _disposeOnClose;
        // The file name reported when Dispose stops waiting for a transaction handle call.
        private readonly string _closeName;

        /// <summary>
        /// Get the BsonMapper used by this database instance and all objects it creates:
        /// the one passed to the constructor, otherwise <see cref="BsonMapper.Global"/> itself.
        /// </summary>
        public BsonMapper Mapper => _context.Mapper;

        internal LiteDatabaseContext Context => _context;

        #endregion

        #region Ctor

        /// <summary>
        /// Starts LiteDB database using a connection string for file system database
        /// </summary>
        public LiteDatabase(string connectionString, BsonMapper mapper = null)
            : this(new ConnectionString(connectionString), mapper)
        {
        }

        /// <summary>
        /// Starts LiteDB database using a connection string for file system database
        /// </summary>
        public LiteDatabase(ConnectionString connectionString, BsonMapper mapper = null)
        {
#if LITEDB_PREDEV
            LiteDBPragmas.EnsurePreDevRiskAcknowledged();
#endif
            if (connectionString == null) throw new ArgumentNullException(nameof(connectionString));

            var resolvedMapper = ResolveMapper(mapper);
            _engine = connectionString.CreateEngine();
            _closeName = connectionString.Filename;
            _context = new LiteDatabaseContext(new UnboundEngine(_engine, _transactionHandles), resolvedMapper);
            _disposeOnClose = true;
        }

        /// <summary>
        /// Starts LiteDB database using a generic Stream implementation (mostly MemoryStream).
        /// </summary>
        /// <param name="stream">DataStream reference </param>
        /// <param name="mapper">BsonMapper mapper reference</param>
        /// <param name="logStream">LogStream reference </param>
        public LiteDatabase(Stream stream, BsonMapper mapper = null, Stream logStream = null)
        {
#if LITEDB_PREDEV
            LiteDBPragmas.EnsurePreDevRiskAcknowledged();
#endif
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            var settings = new EngineSettings
            {
                DataStream = stream,
                LogStream = logStream,
                // Without a log stream the WAL lives only in memory: checkpoint every commit into the
                // caller's stream, without persisting a different CHECKPOINT pragma into it.
                CheckpointEachCommit = logStream == null && stream.CanWrite && stream is not MemoryStream
            };

            var resolvedMapper = ResolveMapper(mapper);
            _engine = new LiteEngine(settings);
            _context = new LiteDatabaseContext(new UnboundEngine(_engine, _transactionHandles), resolvedMapper);
            _disposeOnClose = true;
        }

        /// <summary>
        /// Start LiteDB database using a pre-exiting engine. When LiteDatabase instance dispose engine instance will be disposed too
        /// </summary>
        public LiteDatabase(ILiteEngine engine, BsonMapper mapper = null, bool disposeOnClose = true)
        {
#if LITEDB_PREDEV
            LiteDBPragmas.EnsurePreDevRiskAcknowledged();
#endif
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _context = new LiteDatabaseContext(new UnboundEngine(_engine, _transactionHandles), ResolveMapper(mapper));
            _disposeOnClose = disposeOnClose;
        }

        private static BsonMapper ResolveMapper(BsonMapper mapper)
        {
            // Global itself, never a copy: applications configure it after opening the database, and a
            // copy would silently store and read their data without that configuration.
            return mapper ?? BsonMapper.Global ??
                throw new InvalidOperationException("BsonMapper.Global cannot be null when no mapper is supplied.");
        }

        #endregion

        #region Collections

        internal const string DocumentCollectionJustification =
            "LiteCollection<BsonDocument> never discovers model members: its constructor skips entity mapping for BsonDocument, " +
            "ToDocument returns a BsonDocument unchanged, and Deserialize returns the stored document for typeof(BsonDocument). " +
            "LINQ on it serializes captured values without model mapping and rejects application objects. The only lambdas that still " +
            "reach runtime mapping are object initializers and anonymous types, and for those the C# compiler's own Expression.Bind and " +
            "Expression.New calls already report IL2026 at the consumer's call site. " +
            "The document scenarios of LiteDB.AotSmokeTests run this path trimmed and as Native AOT.";

        /// <summary>
        /// Get a collection using an entity class as strong typed document. If collection does not exist, create a new one.
        /// </summary>
        /// <param name="name">Collection name (case insensitive)</param>
        /// <param name="autoId">Define autoId data type (when object contains no id field)</param>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public ILiteCollection<T> GetCollection<T>(string name, BsonAutoId autoId = BsonAutoId.ObjectId)
        {
            Utils.Reachability.Sometimes("api:ILiteDatabase.GetCollection");
            return new LiteCollection<T>(name, autoId, _context);
        }

        /// <summary>
        /// Gets a typed collection backed exclusively by a source-generated execution map.
        /// </summary>
        /// <typeparam name="T">The explicitly generated entity type.</typeparam>
        /// <param name="name">The required case-insensitive collection name.</param>
        /// <param name="autoId">The auto-ID type when the entity map has no auto-ID member.</param>
        /// <returns>The typed collection.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="name"/> is missing.</exception>
        /// <exception cref="InvalidOperationException">Thrown when no generated mapper is registered or a registered generated execution map requires an unsupported mapper configuration.</exception>
        public ILiteCollection<T> GetGeneratedCollection<T>(string name, BsonAutoId autoId = BsonAutoId.ObjectId)
        {
            if (name.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(name));

            if (Mapper.HasGeneratedEntityMapper(typeof(T)) == false)
            {
                throw new InvalidOperationException($"No source-generated entity mapper is registered for '{typeof(T).FullName}'.");
            }

            if (Mapper.TryGetGeneratedExecutionMap<T>(out var generatedMap) == false)
            {
                throw new InvalidOperationException($"No source-generated execution map is registered for '{typeof(T).FullName}'.");
            }

            Mapper.ValidateGeneratedExecutionConfiguration(generatedMap);
            return new GeneratedLiteCollection<T>(
                name,
                autoId,
                _context,
                Mapper.GetGeneratedEntityMapper(typeof(T)),
                generatedMap,
                () => Mapper.ValidateGeneratedExecutionConfiguration(generatedMap));
        }

        /// <summary>
        /// Get a collection using a name based on typeof(T).Name (BsonMapper.ResolveCollectionName function)
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public ILiteCollection<T> GetCollection<T>()
        {
            return this.GetCollection<T>(null);
        }

        /// <summary>
        /// Get a collection using a name based on typeof(T).Name (BsonMapper.ResolveCollectionName function)
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public ILiteCollection<T> GetCollection<T>(BsonAutoId autoId)
        {
            return this.GetCollection<T>(null, autoId);
        }

        /// <summary>
        /// Get a collection using a generic BsonDocument. If collection does not exist, create a new one.
        /// </summary>
        /// <param name="name">Collection name (case insensitive)</param>
        /// <param name="autoId">Define autoId data type (when document contains no _id field)</param>
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = DocumentCollectionJustification)]
        [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = DocumentCollectionJustification)]
        public ILiteCollection<BsonDocument> GetCollection(string name, BsonAutoId autoId = BsonAutoId.ObjectId)
        {
            if (name.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(name));

            return new LiteCollection<BsonDocument>(name, autoId, _context);
        }

        #endregion

        #region Transaction

        /// <summary>
        /// Initialize a new transaction. Transaction are created "per-thread". There is only one single transaction per thread.
        /// Return true when created; false joins the current thread transaction. Keep the block synchronous, with no await.
        /// </summary>
        [Obsolete("Use BeginTransaction() and Commit/Rollback on the returned transaction. This legacy API is thread-bound and must not cross await.", false)]
        public bool BeginTrans()
        {
            Utils.Reachability.Sometimes("api:ILiteDatabase.Obsolete");
            return _context.Engine.BeginTrans();
        }

        /// <summary>
        /// Whether a write that failed has always ended its transaction. Another engine can fail before its write begins.
        /// </summary>
        internal bool EndsFailedTransactions => _engine.GetType() == typeof(LiteEngine) || _engine.GetType() == typeof(SharedEngine)
#if NET8_0_OR_GREATER
#pragma warning disable LITEDB_EXPERIMENTAL_COORDINATOR
            || _engine.GetType() == typeof(CoordinatedEngine)
#pragma warning restore LITEDB_EXPERIMENTAL_COORDINATOR
#endif
            ;

        /// <summary>
        /// Commit the current thread transaction; throws if only other threads have explicit transactions.
        /// </summary>
        [Obsolete("Use BeginTransaction() and Commit/Rollback on the returned transaction. This legacy API is thread-bound and must not cross await.", false)]
        public bool Commit() => _context.Engine.Commit();

        /// <summary>
        /// Roll back the current thread transaction. Returns false when this thread has none, even while other threads have explicit transactions.
        /// </summary>
        [Obsolete("Use BeginTransaction() and Commit/Rollback on the returned transaction. This legacy API is thread-bound and must not cross await.", false)]
        public bool Rollback() => _context.Engine.Rollback();

        #endregion

        #region FileStorage

        private ILiteStorage<string> _fs = null;

        /// <summary>
        /// Returns a special collection for storage files/stream inside datafile. Use _files and _chunks collection names. FileId is implemented as string. Use "GetStorage" for custom options
        /// </summary>
        public ILiteStorage<string> FileStorage
        {
            [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "The ID type is string. LiteStorage keeps the members of LiteFileInfo<string>, all of which are BSON-native. No application type is reflected.")]
            [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050", Justification = "LiteFileInfo<string> has only BSON-native members, so mapping it constructs no array or generic type at run time.")]
            get { return _fs ??= this.GetStorage<string>(); }
        }

        /// <summary>
        /// Get new instance of Storage using custom FileId type, custom "_files" collection name and custom "_chunks" collection. LiteDB support multiples file storages (using different files/chunks collection names)
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeFileIdMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public ILiteStorage<TFileId> GetStorage<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(AotCompatibility.FileIdMembers)] TFileId>(string filesCollection = "_files", string chunksCollection = "_chunks")
        {
            Utils.Reachability.Sometimes("api:ILiteDatabase.GetStorage");
            return new LiteStorage<TFileId>(this, filesCollection, chunksCollection);
        }

        #endregion

        #region Shortcut

        /// <summary>
        /// Get all collections name inside this database.
        /// </summary>
        public IEnumerable<string> GetCollectionNames()
        {
            // use $cols system collection with type = user only
            var cols = this.GetCollection("$cols")
                .Query()
                .Where("type = 'user'")
                .ToDocuments()
                .Select(x => x["name"].AsString)
                .ToArray();

            return cols;
        }

        /// <summary>
        /// Checks if a collection exists on database. Collection name is case insensitive
        /// </summary>
        public bool CollectionExists(string name)
        {
            if (name.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(name));

            return this.GetCollectionNames().Contains(name, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Drop a collection and all data + indexes
        /// </summary>
        public bool DropCollection(string name)
        {
            if (name.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(name));

            return _context.Engine.DropCollection(name);
        }

        /// <summary>
        /// Rename a collection. Returns false if oldName does not exists or newName already exists
        /// </summary>
        public bool RenameCollection(string oldName, string newName)
        {
            if (oldName.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(oldName));
            if (newName.IsNullOrWhiteSpace()) throw new ArgumentNullException(nameof(newName));

            return _context.Engine.RenameCollection(oldName, newName);
        }

        #endregion

        #region Execute SQL

        /// <summary>
        /// Execute SQL commands and return as data reader.
        /// </summary>
        public IBsonDataReader Execute(TextReader commandReader, BsonDocument parameters = null)
        {
            if (commandReader == null) throw new ArgumentNullException(nameof(commandReader));

            var tokenizer = new Tokenizer(commandReader);
            var sql = new SqlParser(_context.Engine, tokenizer, parameters);
            try { return sql.Execute(); }
            // Also one that cannot be parsed (#2803).
            catch (Exception error) { _context.Engine.Report(error); throw; }
        }

        /// <summary>
        /// Execute SQL commands and return as data reader
        /// </summary>
        public IBsonDataReader Execute(string command, BsonDocument parameters = null)
        {
            if (command == null) throw new ArgumentNullException(nameof(command));

            try { return this.ExecuteSql(command, parameters); }
            catch (Exception error) { _context.Engine.Report(error); throw; }
        }

        /// <summary>
        /// Execute SQL commands and return as data reader
        /// </summary>
        public IBsonDataReader Execute(string command, params BsonValue[] args)
        {
            var p = new BsonDocument();
            var index = 0;

            foreach (var arg in args)
            {
                p[index.ToString()] = arg;
                index++;
            }

            return this.Execute(command, p);
        }

        #endregion

        #region Checkpoint/Rebuild

        /// <summary>
        /// Do database checkpoint. Copy all commited transaction from log file into datafile.
        /// </summary>
        public void Checkpoint()
        {
            _context.Engine.Checkpoint();
        }

        /// <summary>
        /// Rebuild all database to remove unused pages - reduce data file
        /// Every omitted option (password, collation) keeps its current value; decrypting requires RebuildOptions.RemovePassword.
        /// The old files are kept as "-backup" files with their old password, or without one: delete them yourself.
        /// A database in a stream, ":memory:" or ":temp:" is not rebuilt and returns 0; another password or collation, or any
        /// CompactStorage value, throws NotSupportedException.
        /// </summary>
        public long Rebuild(RebuildOptions options = null)
        {
            return _context.Engine.Rebuild(options);
        }

        #endregion

        #region Pragmas

        /// <summary>
        /// Get value from internal engine variables
        /// </summary>
        public BsonValue Pragma(string name)
        {
            return _context.Engine.Pragma(name);
        }

        /// <summary>
        /// Set new value to internal engine variables
        /// </summary>
        public BsonValue Pragma(string name, BsonValue value)
        {
            return _context.Engine.Pragma(name, value);
        }

        /// <summary>
        /// Get/Set database user version - use this version number to control database change model
        /// </summary>
        public int UserVersion
        {
            get => _context.Engine.Pragma(Pragmas.USER_VERSION);
            set => _context.Engine.Pragma(Pragmas.USER_VERSION, value);
        }

        /// <summary>
        /// Get/Set database timeout - this timeout is used to wait for unlock using transactions
        /// </summary>
        public TimeSpan Timeout
        {
            get => TimeSpan.FromSeconds(_context.Engine.Pragma(Pragmas.TIMEOUT).AsInt32);
            set => _context.Engine.Pragma(Pragmas.TIMEOUT, (int)value.TotalSeconds);
        }

        /// <summary>
        /// Get/Set if database will deserialize dates in UTC timezone or Local timezone (default: Local)
        /// </summary>
        public bool UtcDate
        {
            get => _context.Engine.Pragma(Pragmas.UTC_DATE);
            set => _context.Engine.Pragma(Pragmas.UTC_DATE, value);
        }

        /// <summary>
        /// Get/Set database limit size (in bytes). New value must be equals or larger than current database size
        /// </summary>
        public long LimitSize
        {
            get => _context.Engine.Pragma(Pragmas.LIMIT_SIZE);
            set => _context.Engine.Pragma(Pragmas.LIMIT_SIZE, value);
        }

        /// <summary>
        /// Get/Set in how many pages (8 Kb each page) log file will auto checkpoint (copy from log file to data file). Use 0 to manual-only checkpoint (and no checkpoint on dispose, except for a stream database without a log stream, whose commits would be lost)
        /// Default: 1000 pages
        /// </summary>
        public int CheckpointSize
        {
            get => _context.Engine.Pragma(Pragmas.CHECKPOINT);
            set => _context.Engine.Pragma(Pragmas.CHECKPOINT, value);
        }

        /// <summary>
        /// Get database collection (this options can be changed only in rebuild proces)
        /// </summary>
        public Collation Collation
        {
            get => new Collation(_context.Engine.Pragma(Pragmas.COLLATION).AsString);
        }

        #endregion

        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        ~LiteDatabase()
        {
            this.Dispose(false);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposing) return;
            // Closing from inside an executing handle operation is refused before any state changes:
            // the database stays open and usable (phase 4).
            _transactionHandles.ThrowIfClosingFromHandleCall();
            Exception failure = null;
            var refused = _transactionHandles.Refused;
            // False past the close's bound: the thread that finishes the close then releases the engine.
            var settled = false;
            // An engine that stays open keeps its ordinary transactions: they are the engine owner's.
            var endOrdinary = _disposeOnClose && _engine is LiteEngine direct ? direct.EndOrdinaryTransactions : (Action)null;
            try { settled = _transactionHandles.Close(this.ReleaseAfterClose, _closeName, endOrdinary); }
            catch (Exception error)
            {
                failure = error;
                settled = true;
            }
            var released = !settled || !_disposeOnClose || this.ReleaseEngine(failure);
            if (failure == null) return;
            // As the Dispose of the handle: when only a rollback failed, the failed call can be why this using block ends (#2803).
            if (refused == null || !released) failure.Rethrow();
            refused.Attach("LiteDB.TransactionCleanupError", failure);
        }
    }
}
