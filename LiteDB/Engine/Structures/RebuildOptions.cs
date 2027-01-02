using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// What a rebuild changes. A database in a stream, ":memory:" or ":temp:" is not rebuilt: there another password or
    /// collation, or any <see cref="CompactStorage"/> value, throws <see cref="NotSupportedException"/>.
    /// </summary>
    public class RebuildOptions
    {
        /// <summary>
        /// A random BuildID identifier
        /// </summary>
        private string _buildId = Guid.NewGuid().ToString("d").ToLower().Substring(6);

        /// <summary>
        /// Rebuild database with a new password. Null keeps the current password (or keeps the database
        /// unencrypted); an empty string is a valid password. Use <see cref="RemovePassword"/> to decrypt.
        /// </summary>
        /// <remarks>
        /// The old files stay beside the database as "-backup" files with their old password. After a first password
        /// they hold everything unencrypted: delete them yourself once the rebuilt database is verified.
        /// </remarks>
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
        /// Unique indexes that recovered documents contradict, each with its report. Set only for AutoRebuild, which then
        /// starts again without them: a rebuild that the caller asked for fails instead.
        /// </summary>
        internal IDictionary<(string Collection, string Name), FileReaderError> LostIndexes { get; set; }

        /// <summary>
        /// Get a list of errors during rebuild process
        /// </summary>
        public IEnumerable<BsonDocument> GetErrorReport()
        {
            var docs = this.Errors.Select(x => new BsonDocument
            {
                ["buildId"] = _buildId,
                ["created"] = x.Created,
                ["pageID"] = (int)x.PageID,
                ["positionID"] = (long)x.Position,
                ["origin"] = x.Origin.ToString(),
                ["pageType"] = x.PageType.ToString(),
                ["message"] = x.Message,
                ["exception"] = new BsonDocument
                {
                    ["code"] = (x.Exception is LiteException lex ? lex.ErrorCode : -1),
                    ["hresult"] = x.Exception.HResult,
                    ["type"] = x.Exception.GetType().FullName,
                    ["inner"] = x.Exception.InnerException?.Message,
                    ["stacktrace"] = x.Exception.StackTrace
                },
            });

            return docs;
        }
    }
}
