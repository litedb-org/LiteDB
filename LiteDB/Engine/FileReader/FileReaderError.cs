using System;
using System.Collections.Generic;
using System.Text;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// </summary>
    internal class FileReaderError
    {
        public DateTime Created { get; } = DateTime.Now;
        public FileOrigin Origin { get; set; }
        public long Position { get; set;  }
        public uint? PageID { get; set; }
        public PageType PageType { get; set; }
        public string Collection { get; set; }
        public string Message { get; set; }

        /// <summary>The _id of a document that was not imported</summary>
        public BsonValue DocumentId { get; set; }

        /// <summary>The _id of the document that was imported instead</summary>
        public BsonValue KeptId { get; set; }

        /// <summary>The document that was not imported (as BSON bytes when it is nested deeply)</summary>
        public BsonValue Document { get; set; }

        public Exception Exception { get; set; }
    }
}