using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// </summary>
    public class RebuildOptions
    {
        internal const string ERRORS_COLLECTION = "_rebuild_errors";

        /// <summary>
        /// A random BuildID identifier
        /// </summary>
        private string _buildId = Guid.NewGuid().ToString("d").ToLower().Substring(6);

        /// <summary>
        /// Rebuild database with a new password. Null keeps the current password (or keeps the database
        /// unencrypted); an empty string is a valid password. Use <see cref="RemovePassword"/> to decrypt.
        /// </summary>
        public string Password { get; set; } = null;

        /// <summary>
        /// Choose the document write policy for the rebuilt file. Null retains
        /// the engine policy. Auto rebuilds into the compact-capable format.
        /// Vector data still requires v9.
        /// </summary>
        public CompactStorageMode? CompactStorage { get; set; }

        /// <summary>
        /// When set true, rebuild into an unencrypted database. Cannot be combined with <see cref="Password"/>.
        /// </summary>
        public bool RemovePassword { get; set; } = false;

        /// <summary>
        /// Password of the rebuilt database: losing encryption is never a side effect of an omitted Password.
        /// </summary>
        internal string ResolvePassword(string currentPassword)
        {
            if (this.RemovePassword == false) return this.Password ?? currentPassword;

            if (this.Password != null)
            {
                throw new ArgumentException("RebuildOptions cannot both set a Password and RemovePassword.");
            }

            return null;
        }

        /// <summary>
        /// Define a new collation when rebuilding. Null preserves the current database collation.
        /// </summary>
        public Collation Collation { get; set; } = null;

        /// <summary>
        /// When set true, if any problem occurs in rebuild, a _rebuild_errors collection
        /// will contains all errors found
        /// </summary>
        public bool IncludeErrorReport { get; set; } = true;

        /// <summary>
        /// After run rebuild process, get a error report (empty if no error detected)
        /// </summary>
        internal IList<FileReaderError> Errors { get; } = new List<FileReaderError>();

        /// <summary>
        /// Get a list of errors during rebuild process
        /// </summary>
        public IEnumerable<BsonDocument> GetErrorReport()
        {
            return this.Errors.Select(this.CreateReport);
        }

        /// <summary>
        /// Create the _rebuild_errors document of a single error
        /// </summary>
        internal BsonDocument CreateReport(FileReaderError x)
        {
            var exception = x.Exception ?? new LiteException(LiteException.INVALID_DATABASE, x.Message);
            var doc = new BsonDocument
            {
                ["buildId"] = _buildId,
                ["created"] = x.Created,
                ["pageID"] = x.PageID.HasValue ? (int)x.PageID.Value : BsonValue.Null,
                ["positionID"] = (long)x.Position,
                ["origin"] = x.Origin.ToString(),
                ["pageType"] = x.PageType.ToString(),
                ["collection"] = x.Collection,
                ["message"] = x.Message,
                ["exception"] = new BsonDocument
                {
                    ["code"] = (exception is LiteException lex ? lex.ErrorCode : -1),
                    ["hresult"] = exception.HResult,
                    ["type"] = exception.GetType().FullName,
                    ["inner"] = exception.InnerException?.Message,
                    ["stacktrace"] = exception.StackTrace
                },
            };

            if (x.DocumentId != null) doc["documentId"] = x.DocumentId;
            if (x.KeptId != null) doc["keptId"] = x.KeptId;
            if (x.Document != null) doc["document"] = x.Document;
            if (x.Part != null) doc["part"] = x.Part.Value;
            if (x.Parts != null) doc["parts"] = x.Parts.Value;

            return doc;
        }
    }
}
