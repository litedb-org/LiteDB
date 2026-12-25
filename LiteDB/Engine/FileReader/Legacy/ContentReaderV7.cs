using System;
using System.Collections.Generic;
using System.IO;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// What is known about a data block. The document is not kept after its first use.
    /// </summary>
    internal sealed class ContentV7
    {
        public BsonDocument Document;
        public BsonValue Id;
        public DocumentBytesV7 Bytes;
        public Exception Error;

        /// <summary>
        /// The error is about another document that was read before, not about this content
        /// </summary>
        public bool IsTaken;
    }

    /// <summary>
    /// Decodes the documents of a v7 datafile, and remembers the _id of those that can be asked for again
    /// </summary>
    internal sealed class ContentReaderV7
    {
        private readonly DataReaderV7 _data;

        // ids of blocks that can be asked for again, so that no document is decoded for each entry that leads to it
        private readonly Dictionary<AddressV7, ContentV7> _known = new Dictionary<AddressV7, ContentV7>();

        public ContentReaderV7(DataReaderV7 data)
        {
            _data = data;
        }

        /// <summary>
        /// Decode a document
        /// </summary>
        public ContentV7 Read(DataBlockV7 block, BsonValue wanted)
        {
            var content = new ContentV7();

            try
            {
                content.Bytes = _data.Read(block);

                if (content.Bytes.Data == null)
                {
                    content.Id = wanted;
                    return content;
                }

                content.Document = BsonSerializer.Deserialize(content.Bytes.Data);

                var id = content.Document["_id"];

                if (id.IsNull || id.IsMinValue || id.IsMaxValue) throw PageV7.Damaged($"its _id has type {id.Type}");

                var length = IndexNode.GetKeyLength(id, true);

                if (length > MAX_INDEX_KEY_LENGTH) throw PageV7.Damaged($"its _id has {length} bytes, more than an index key can have");

                content.Id = id;
            }
            catch (Exception ex) when (ex is IOException == false && ex is OutOfMemoryException == false)
            {
                content.Document = null;
                content.Error = ex;
            }

            return content;
        }

        private static AddressV7 GetContentKey(DataBlockV7 block) =>
            block.IsExtended ? new AddressV7(block.ExtendPageID, ushort.MaxValue) : block.Place;

        public ContentV7 GetKnown(DataBlockV7 block) => _known.TryGetValue(GetContentKey(block), out var content) ? content : null;

        /// <summary>
        /// Get what is known if it tells that the block has no document with the wanted _id. Returns null if the
        /// block must be read.
        /// </summary>
        public ContentV7 GetKnown(DataBlockV7 block, BsonValue wanted)
        {
            var known = this.GetKnown(block);

            if (known == null || known.Error != null) return known;

            return wanted is null || IsSameKey(wanted, known.Id) ? null : known;
        }

        public void Remember(DataBlockV7 block, ContentV7 content)
        {
            if (content.IsTaken) return;

            var bytes = new DocumentBytesV7 { Length = content.Bytes?.Length ?? 0, IsDoubtful = content.Bytes?.IsDoubtful == true };

            _known[GetContentKey(block)] = new ContentV7 { Id = content.Id, Bytes = bytes, Error = content.Error };
        }

        /// <summary>
        /// Convert the _id of a file chunk into the format of v5
        /// </summary>
        public static bool TryConvertChunkId(BsonValue id, out BsonValue chunkId)
        {
            chunkId = null;

            if (id.IsString == false) return false;

            var parts = id.AsString.Split('\\');

            if (parts.Length < 2 || !int.TryParse(parts[1], out var n)) return false;

            chunkId = new BsonDocument
            {
                ["f"] = parts[0],
                ["n"] = n
            };

            return IndexNode.GetKeyLength(chunkId, true) <= MAX_INDEX_KEY_LENGTH;
        }

        /// <summary>
        /// Compare the key of an index entry with the _id of a document
        /// </summary>
        public static bool IsSameKey(BsonValue key, BsonValue id)
        {
            if (key is null || id is null) return false;

            // the index stores ticks, the document stores milliseconds
            if (key.IsDateTime && id.IsDateTime)
            {
                return key.AsDateTime.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond ==
                    id.AsDateTime.ToUniversalTime().Ticks / TimeSpan.TicksPerMillisecond;
            }

            return key.Type == id.Type && key.CompareTo(id, Collation.Binary) == 0;
        }
    }
}
