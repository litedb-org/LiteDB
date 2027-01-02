using LiteDB.Engine;
using System;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// The main exception for LiteDB
    /// </summary>
    public class LiteException : Exception
    {
        #region Errors code

        public const int FILE_NOT_FOUND = 101;
        public const int DATABASE_SHUTDOWN = 102;
        public const int INVALID_DATABASE = 103;
        public const int FILE_SIZE_EXCEEDED = 105;
        public const int COLLECTION_LIMIT_EXCEEDED = 106;
        public const int INDEX_DROP_ID = 108;
        public const int INDEX_DUPLICATE_KEY = 110;
        public const int INVALID_INDEX_KEY = 111;
        public const int INDEX_NOT_FOUND = 112;
        public const int INVALID_DBREF = 113;
        public const int LOCK_TIMEOUT = 120;
        public const int INVALID_COMMAND = 121;
        public const int ALREADY_EXISTS_COLLECTION_NAME = 122;
        public const int ALREADY_OPEN_DATAFILE = 124;
        public const int INVALID_TRANSACTION_STATE = 126;
        public const int INDEX_NAME_LIMIT_EXCEEDED = 128;
        public const int INVALID_INDEX_NAME = 129;
        public const int INVALID_COLLECTION_NAME = 130;
        public const int TEMP_ENGINE_ALREADY_DEFINED = 131;
        public const int INVALID_EXPRESSION_TYPE = 132;
        public const int COLLECTION_NOT_FOUND = 133;
        public const int COLLECTION_ALREADY_EXIST = 134;
        public const int INDEX_ALREADY_EXIST = 135;
        public const int INVALID_UPDATE_FIELD = 136;
        public const int ENGINE_DISPOSED = 137;
        /// <summary>The file header declares an unsupported engine format.</summary>
        public const int UNSUPPORTED_FILE_VERSION = 138;
        /// <summary>A rebuild installation requires recovery before the database can be opened.</summary>
        public const int REBUILD_INCOMPLETE = 139;
        /// <summary>A persisted page or WAL frame failed checksum validation.</summary>
        public const int CHECKSUM_MISMATCH = 140;
        /// <summary>A write was attempted through another facade while this thread owns an explicit transaction.</summary>
        public const int SAME_THREAD_TRANSACTION = 141;
        /// <summary>An internal ANN search requires a connected, current vector index.</summary>
        public const int VECTOR_REPAIR_DEFERRED = 142;
        /// <summary>
        /// BeginTrans or Commit was refused because an open query or a running operation uses the transaction
        /// of this thread. The transaction goes on.
        /// </summary>
        public const int TRANSACTION_IN_USE = 143;

        public const int INVALID_FORMAT = 200;
        public const int DOCUMENT_MAX_DEPTH = 201;
        public const int INVALID_CTOR = 202;
        public const int UNEXPECTED_TOKEN = 203;
        public const int INVALID_DATA_TYPE = 204;
        public const int PROPERTY_NOT_MAPPED = 206;
        public const int INVALID_TYPED_NAME = 207;
        public const int PROPERTY_READ_WRITE = 209;
        public const int INITIALSIZE_CRYPTO_NOT_SUPPORTED = 210;
        public const int INVALID_INITIALSIZE = 211;
        public const int INVALID_NULL_CHAR_STRING = 212;
        public const int INVALID_FREE_SPACE_PAGE = 213;
        public const int DATA_TYPE_NOT_ASSIGNABLE = 214;
        public const int AVOID_USE_OF_PROCESS = 215;
        public const int NOT_ENCRYPTED = 216;
        public const int INVALID_PASSWORD = 217;
        public const int ILLEGAL_DESERIALIZATION_TYPE = 218;
        public const int ENTITY_INITIALIZATION_FAILED = 219;
        public const int MAPPER_NOT_FOUND = 220;
        public const int MAPPING_ERROR = 221;
        

        /// <summary>A compact document or its schema metadata is corrupt.</summary>
        public const int CORRUPT_DOCUMENT = 998;
        public const int INVALID_DATAFILE_STATE = 999;

        #endregion

        #region Ctor

        public int ErrorCode { get; private set; }
        public long Position { get; private set; }

        // Mapper member failure: an outer entity extends the path instead of wrapping the exception again.
        internal MappingFailure Mapping { get; set; }

        /// <inheritdoc/>
        // GetObjectData keeps the message the exception was created with; an extended path is not in it.
        public override string Message => Mapping?.IsExtended == true ? Mapping.Describe(this.InnerException) : base.Message;

        // Refused by NestingGuard: handlers on the way up must not need more stack.
        internal bool StackExhausted { get; private set; }

        // Some detected metadata damage must refuse the operation while preserving
        // the original file for an explicit rebuild or index recreation.
        internal bool PreserveStorageOnRefusal { get; set; }

        public LiteException(int code, string message)
            : base(message)
        {
            this.ErrorCode = code;
        }

        internal LiteException(int code, Exception inner, MappingFailure mapping)
            : base(mapping.CreateMessage(inner), inner)
        {
            this.ErrorCode = code;
            this.Mapping = mapping;
        }

        internal LiteException(int code, string message, params object[] args)
            : base(FormatMessage(message, args))
        {
            this.ErrorCode = code;
        }

        internal LiteException(int code, Exception inner, string message, params object[] args)
            : base(FormatMessage(message, args), inner)
        {
            this.ErrorCode = code;
        }

        private static string FormatMessage(string message, object[] args)
        {
            return args == null || args.Length == 0 ? message : string.Format(message, args);
        }

        /// <summary>
        /// Critical error should be stop engine and release data files and all memory allocation
        /// </summary>
        public bool IsCritical => this.ErrorCode >= 900;

        #endregion

        #region Method Errors

        internal static LiteException FileNotFound(object fileId)
        {
            return new LiteException(FILE_NOT_FOUND, "File '{0}' not found.", fileId);
        }

        internal static LiteException DatabaseShutdown()
        {
            return new LiteException(DATABASE_SHUTDOWN, "Database is in shutdown process.");
        }

        internal static LiteException InvalidDatabase()
        {
            return new LiteException(INVALID_DATABASE, "File is not a valid LiteDB database format or contains a invalid password.");
        }

        internal static LiteException UnsupportedFileVersion(byte version)
        {
            Reachability.Sometimes("refusal:unsupported-file-version");
            return new LiteException(UNSUPPORTED_FILE_VERSION,
                "Database format version {0} is unsupported. This engine reads versions 8, 9, 10, 11, 12 and 13; use a compatible LiteDB engine.", version);
        }

        internal static LiteException VectorRepairDeferred(string index, int budget)
        {
            return new LiteException(VECTOR_REPAIR_DEFERRED,
                "Vector index repair deferred for '{0}' after bounded connectivity repair (base budget {1} nodes). " +
                "Run Rebuild() after stopping old-version writers; public vector queries use an exact document scan meanwhile.",
                index, budget);
        }

        internal static LiteException FileSizeExceeded(long limit)
        {
            return new LiteException(FILE_SIZE_EXCEEDED, "Database size exceeds limit of {0}.", FileHelper.FormatFileSize(limit));
        }

        internal static LiteException CollectionLimitExceeded(int limit)
        {
            return new LiteException(COLLECTION_LIMIT_EXCEEDED, "This database exceeded the maximum limit of collection names size: {0} bytes", limit);
        }

        internal static LiteException IndexNameLimitExceeded(int limit)
        {
            return new LiteException(INDEX_NAME_LIMIT_EXCEEDED, "This collection exceeded the maximum limit of indexes names/expression size: {0} bytes", limit);
        }

        internal static LiteException InvalidIndexName(string name, string collection, string reason)
        {
            return new LiteException(INVALID_INDEX_NAME, "Invalid index name '{0}' on collection '{1}': {2}", name, collection, reason);
        }

        internal static LiteException InvalidCollectionName(string name, string reason)
        {
            return new LiteException(INVALID_COLLECTION_NAME, "Invalid collection name '{0}': {1}", name, reason);
        }

        internal static LiteException IndexDropId()
        {
            return new LiteException(INDEX_DROP_ID, "Primary key index '_id' can't be dropped.");
        }

        internal static LiteException TempEngineAlreadyDefined()
        {
            return new LiteException(TEMP_ENGINE_ALREADY_DEFINED, "Temporary engine already defined or auto created.");
        }

        internal static LiteException CollectionNotFound(string key)
        {
            return new LiteException(COLLECTION_NOT_FOUND, "Collection not found: '{0}'", key);
        }

        internal static LiteException InvalidExpressionType(BsonExpression expr, BsonExpressionType type)
        {
            return new LiteException(INVALID_EXPRESSION_TYPE, "Expression '{0}' must be a {1} type.", expr.Source, type);
        }

        internal static LiteException ParameterWithoutValue(string name, BsonExpression expr = null)
        {
            var source = expr == null ? "" : " in the expression '" + expr.ExactSource + "'";

            if (expr?.IsGroupKey(name) == true)
            {
                return new LiteException(INVALID_EXPRESSION_TYPE, "Parameter '@key' has no value{0}. Pass a value for it. " +
                    "Without one it is the key of a group, which only the SELECT, HAVING and ORDER BY of a grouped query have.", source);
            }

            return new LiteException(INVALID_EXPRESSION_TYPE, "Parameter '@{0}' has no value{1}. Pass a value for it (BsonValue.Null if null is meant). " +
                "The text of an expression does not contain the values of its parameters.", name, source);
        }

        internal static LiteException InvalidExpressionTypePredicate(BsonExpression expr)
        {
            return new LiteException(INVALID_EXPRESSION_TYPE, "Expression '{0}' are not supported as predicate expression.", expr.Source);
        }

        internal static LiteException CollectionAlreadyExist(string key)
        {
            return new LiteException(COLLECTION_ALREADY_EXIST, "Collection already exist: '{0}'", key);
        }

        internal static LiteException IndexAlreadyExist(string name)
        {
            return new LiteException(INDEX_ALREADY_EXIST, "Index name '{0}' already exist with a differnt expression. Try drop index first.", name);
        }

        internal static LiteException IndexAlreadyExistNotUnique(string name)
        {
            return new LiteException(INDEX_ALREADY_EXIST, "Index name '{0}' already exist and is not unique. Try drop index first.", name);
        }

        internal static LiteException InvalidUpdateField(string field)
        {
            return new LiteException(INVALID_UPDATE_FIELD, "'{0}' can't be modified in UPDATE command.", field);
        }

        internal static LiteException IndexDuplicateKey(string field, BsonValue key, TimeZoneInfo zone = null, DateTime? local = null)
        {
            var message = "Cannot insert duplicate key in unique index '{0}'. The duplicate value is '{1}'.";

            // #2357: the duplicate is real, but baffling when the two inputs looked different. A date that was read is exact
            if (key.IsDateTime && !key.IsStoredLocalDate && CollapsesAcrossDaylightSaving(local ?? key.AsDateTime, zone ?? TimeZoneInfo.Local)) message += DaylightSavingKeyHint;

            return new LiteException(INDEX_DUPLICATE_KEY, message, field, key);
        }

        private const string DaylightSavingKeyHint =
            " DateTime values are stored as UTC, so two local times can become the same key around a daylight saving change:" +
            " a time skipped in spring maps onto the following hour, and the repeated hour in autumn is a single value." +
            " Use DateTimeKind.Utc values for keys and set UtcDate = true to read them back unshifted," +
            " or enable RejectInvalidLocalTime to reject skipped local times before they are stored.";

        /// <summary>
        /// True when another local time maps to the same UTC instant as this one: the key is a skipped or repeated local
        /// time, or it is the valid time a skipped one lands on (the key an ascending insert reports as the duplicate).
        /// </summary>
        private static bool CollapsesAcrossDaylightSaving(DateTime key, TimeZoneInfo zone)
        {
            if (key.Kind == DateTimeKind.Utc || key == DateTime.MinValue || key == DateTime.MaxValue) return false;

            var local = DateTime.SpecifyKind(key, DateTimeKind.Unspecified);

            if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) return true;

            foreach (var rule in zone.GetAdjustmentRules())
            {
                if (local.Date < rule.DateStart || local.Date > rule.DateEnd || rule.DaylightDelta == TimeSpan.Zero) continue;
                if (local - DateTime.MinValue < rule.DaylightDelta) continue;
                if (zone.IsInvalidTime(local - rule.DaylightDelta)) return true;
            }

            return false;
        }

        internal static LiteException InvalidIndexKey(string text)
        {
            return new LiteException(INVALID_INDEX_KEY, text);
        }

        internal static LiteException IndexNotFound(string name)
        {
            return new LiteException(INDEX_NOT_FOUND, "Index not found '{0}'.", name);
        }

        internal static LiteException LockTimeout(string mode, TimeSpan ts)
        {
            return new LiteException(LOCK_TIMEOUT, "Database lock timeout when entering in {0} mode after {1}", mode, ts.ToString());
        }

        internal static LiteException LockTimeout(string mode, string collection, TimeSpan ts)
        {
            return new LiteException(LOCK_TIMEOUT, "Collection '{0}' lock timeout when entering in {1} mode after {2}", collection, mode, ts.ToString());
        }

        internal static LiteException SameThreadTransaction()
        {
            return new LiteException(SAME_THREAD_TRANSACTION,
                "Another LiteDB facade owns an explicit transaction on this thread. Complete it before writing through this facade.");
        }

        internal static LiteException InvalidCommand(string command)
        {
            return new LiteException(INVALID_COMMAND, "Command '{0}' is not a valid shell command.", command);
        }

        internal static LiteException AlreadyExistsCollectionName(string newName)
        {
            return new LiteException(ALREADY_EXISTS_COLLECTION_NAME, "New collection name '{0}' already exists.", newName);
        }

        internal static LiteException AlreadyOpenDatafile(string filename)
        {
            return new LiteException(ALREADY_OPEN_DATAFILE, "Your datafile '{0}' is open in another process.", filename);
        }

        internal static LiteException InvalidDbRef(string path)
        {
            return new LiteException(INVALID_DBREF, "Invalid value for DbRef in path '{0}'. Value must be document like {{ $ref: \"?\", $id: ? }}", path);
        }

        internal static LiteException AlreadyExistsTransaction()
        {
            return new LiteException(INVALID_TRANSACTION_STATE, "The current thread already contains an open transaction. Use the Commit/Rollback method to release the previous transaction.");
        }

        internal static LiteException CollectionLockerNotFound(string collection)
        {
            return new LiteException(INVALID_TRANSACTION_STATE, "Collection locker '{0}' was not found inside dictionary.", collection);
        }

        internal static LiteException InvalidFormat(string field)
        {
            return new LiteException(INVALID_FORMAT, "Invalid format: {0}", field);
        }

        internal static LiteException InvalidText(BsonValue text, string function, Collation collation)
        {
            return new LiteException(INVALID_FORMAT, "{0} cannot convert {1} in this query (culture of the database: '{2}').", function, text, collation.Culture.Name);
        }

        internal static LiteException NotCaptured(string reason)
        {
            return new LiteException(INVALID_FORMAT, "This query needs a value that cannot be computed: {0}", reason);
        }

        internal static LiteException DocumentMaxDepth(int depth, Type type)
        {
            return new LiteException(DOCUMENT_MAX_DEPTH, "Document has more than {0} nested documents in '{1}'. Check for circular references (use DbRef).", depth, type == null ? "-" : type.FullName);
        }

        internal static LiteException DocumentNestingLimit(int depth)
        {
            return new LiteException(DOCUMENT_MAX_DEPTH, "Document exceeds the maximum nesting depth of {0} documents and arrays, counting the document itself. Check for circular references.", depth);
        }

        internal static LiteException DocumentSizeExceeded(int limit)
        {
            return new LiteException(0, "Document size exceed {0} limit", limit);
        }

        internal static LiteException VectorTooLong(int length)
        {
            return new LiteException(INVALID_DATA_TYPE, "Vector has {0} values, but a stored vector can have at most {1}.", length, ushort.MaxValue);
        }

        internal static LiteException DocumentNestingStack()
        {
            return new LiteException(DOCUMENT_MAX_DEPTH, "Documents and arrays are nested too deeply for the stack of this thread. Check for circular references, or run the operation on a thread with a larger stack.") { StackExhausted = true };
        }

        internal static LiteException InvalidCtor(Type type, Exception inner)
        {
            return new LiteException(INVALID_CTOR, inner, "Failed to create instance for type '{0}' from assembly '{1}'. Checks if the class has a public constructor with no parameters.", type.FullName, type.AssemblyQualifiedName);
        }

        internal static LiteException UnexpectedToken(Token token, string expected = null)
        {
            var position = (token?.Position - (token?.Value?.Length ?? 0)) ?? 0;
            var str = token?.Type == TokenType.EOF ? "[EOF]" : token?.Value ?? "";
            var exp = expected == null ? "" : $" Expected `{expected}`.";

            return new LiteException(UNEXPECTED_TOKEN, $"Unexpected token `{str}` in position {position}.{exp}")
            {
                Position = position
            };
        }

        internal static LiteException UnexpectedToken(string message, Token token)
        {
            var position = (token?.Position - (token?.Value?.Length ?? 0)) ?? 0;

            return new LiteException(UNEXPECTED_TOKEN, message)
            {
                Position = position
            };
        }

        internal static LiteException InvalidDataType(string field, BsonValue value)
        {
            return new LiteException(INVALID_DATA_TYPE, "Invalid BSON data type '{0}' on field '{1}'.", value.Type, field);
        }

        internal static LiteException PropertyReadWrite(PropertyInfo prop)
        {
            return new LiteException(PROPERTY_READ_WRITE, "'{0}' property must have public getter and setter.", prop.Name);
        }

        internal static LiteException PropertyNotMapped(string name)
        {
            return new LiteException(PROPERTY_NOT_MAPPED, "Property '{0}' was not mapped into BsonDocument.", name);
        }

        internal static LiteException InvalidTypedName(string type)
        {
            return new LiteException(INVALID_TYPED_NAME, "Type '{0}' not found in current domain (_type format is 'Type.FullName, AssemblyName').", type);
        }

        internal static LiteException InitialSizeCryptoNotSupported()
        {
            return new LiteException(INITIALSIZE_CRYPTO_NOT_SUPPORTED, "Initial Size option is not supported for encrypted datafiles.");
        }

        internal static LiteException InvalidInitialSize()
        {
            return new LiteException(INVALID_INITIALSIZE, "Initial Size must be a multiple of page size ({0} bytes).", PAGE_SIZE);
        }

        internal static LiteException EngineDisposed()
        {
            return new LiteException(ENGINE_DISPOSED, "This engine instance already disposed.");
        }

        /// <summary>Another thread disposed the database while this call was running.</summary>
        internal static LiteException CallCutOff(Exception inner = null)
        {
            return new LiteException(ENGINE_DISPOSED, inner,
                "This engine instance was disposed while the operation was running. The operation was stopped and changes it had not committed were rolled back.");
        }

        /// <summary>Another thread closed the engine while this call was committing.</summary>
        internal static LiteException CommitCutOff(Exception inner)
        {
            return new LiteException(ENGINE_DISPOSED, inner,
                "This engine instance was disposed while a commit was running. Reopen the database to see whether the commit was saved: {0}", inner.Message);
        }

        internal static LiteException InvalidNullCharInString()
        {
            return new LiteException(INVALID_NULL_CHAR_STRING, "Invalid null character (\\0) was found in the string");
        }

        internal static LiteException InvalidPageType(PageType pageType, BasePage page)
        {
            var sb = new StringBuilder($"Invalid {pageType} on {page.PageID}. ");

            sb.Append($"Full zero: {page.Buffer.All(0)}. ");
            sb.Append($"Page Type: {page.PageType}. ");
            sb.Append($"Prev/Next: {page.PrevPageID}/{page.NextPageID}. ");
            sb.Append($"UniqueID: {page.Buffer.UniqueID}. ");
            sb.Append($"ShareCounter: {page.Buffer.ShareCounter}. ");

            return new LiteException(0, sb.ToString());
        }

        internal static LiteException InvalidFreeSpacePage(uint pageID, int freeBytes, int length)
        {
            return new LiteException(INVALID_FREE_SPACE_PAGE, $"An operation that would corrupt page {pageID} was prevented. The operation required {length} free bytes, but the page had only {freeBytes} available.");
        }

        internal static LiteException DataTypeNotAssignable(string type1, string type2)
        {
            return new LiteException(DATA_TYPE_NOT_ASSIGNABLE, $"Data type {type1} is not assignable from data type {type2}");
        }
            
        internal static LiteException FileNotEncrypted()
        {
            return new LiteException(NOT_ENCRYPTED, "File is not encrypted.");
        }

        internal static LiteException InvalidPassword()
        {
            return new LiteException(INVALID_PASSWORD, "Invalid password.");
        }

        internal static LiteException IllegalDeserializationType(string typeName)
        {
            return new LiteException(ILLEGAL_DESERIALIZATION_TYPE, $"Illegal deserialization type: {typeName}");
        }

        internal static LiteException InvalidDatafileState(string message)
        {
            return new LiteException(INVALID_DATAFILE_STATE, message);
        }

        internal static LiteException UncheckedDateId(string collection)
        {
            return new LiteException(INVALID_DATAFILE_STATE,
                $"The primary key of collection '{collection}' is damaged and can hold dates under keys of an earlier version, so a new _id with a date " +
                "could exist already. Rebuild the database first.")
            { PreserveStorageOnRefusal = true };
        }

        internal static LiteException InvalidVectorMetadata(string message)
        {
            return new LiteException(INVALID_DATAFILE_STATE, message) { PreserveStorageOnRefusal = true };
        }

        #endregion
    }
}
