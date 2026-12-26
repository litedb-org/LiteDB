using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Implement lookup based only in index Key
    /// </summary>
    internal class IndexLookup : IDocumentLookup
    {
        private readonly IndexService _indexer;
        private readonly string _name;
        private readonly IDocumentLookup _documentLookup;
        private readonly bool _utcDate;

        public IndexLookup(IndexService indexer, string name, IDocumentLookup documentLookup, bool utcDate)
        {
            _indexer = indexer;
            _name = name;
            _documentLookup = documentLookup;
            _utcDate = utcDate;
        }

        public BsonDocument Load(IndexNode node)
        {
            ENSURE(node.DataBlock.IsEmpty == false, "Never should be empty rawid");

            // Index keys decode dates as UTC, for comparisons only. Read date-bearing
            // projections from the document to honor UtcDate and preserve the stored
            // value without changing the interpretation/order of existing indexes.
            if (ContainsDate(node.Key))
            {
                var document = this.LoadDocument(node.DataBlock);
                document.RawId = node.Position;
                return document;
            }

            var doc = new BsonDocument
            {
                [_name] = node.Key,
            };

            // Sort and aggregate replay return this address to this same lookup.
            // It loads index nodes, so retain their positions rather than data blocks.
            doc.RawId = node.Position;

            return doc;
        }

        private static bool ContainsDate(BsonValue value)
        {
            if (value.IsDateTime) return true;
            if (value.IsDocument)
            {
                foreach (var item in value.AsDocument)
                    if (ContainsDate(item.Value)) return true;
            }
            else if (value.IsArray)
            {
                foreach (var item in value.AsArray)
                    if (ContainsDate(item)) return true;
            }
            return false;
        }

        public BsonDocument Load(PageAddress rawId)
        {
            return this.Load(this.GetNode(rawId));
        }

        /// <summary>
        /// Get the address of the document behind a RawId of this lookup. An index node can go with a change of its row.
        /// </summary>
        internal PageAddress GetDataBlock(PageAddress rawId) => this.GetNode(rawId).DataBlock;

        private IndexNode GetNode(PageAddress rawId)
        {
            try
            {
                return _indexer.GetNode(rawId);
            }
            catch (Exception ex) when (ReadFailure.Mark(ex)) { throw; }
        }

        /// <summary>
        /// Load the same content as from the index, but from the document
        /// </summary>
        internal BsonDocument LoadKey(PageAddress dataBlock)
        {
            // a missing field has the key null
            return new BsonDocument { [_name] = this.LoadDocument(dataBlock)[_name] };
        }

        private BsonDocument LoadDocument(PageAddress dataBlock)
        {
            var document = _documentLookup.Load(dataBlock);

            return _utcDate ? document : ConvertDates(document).AsDocument;
        }

        private static BsonValue ConvertDates(BsonValue value)
        {
            if (value.IsDateTime)
            {
                var date = value.AsDateTime;
                if (date == DateTime.MinValue || date == DateTime.MaxValue) return value;
                return BsonValue.FromDecodedDateTime(date.ToLocalTime());
            }
            if (value.IsDocument)
            {
                var source = value.AsDocument;
                var document = new BsonDocument { RawId = source.RawId };
                foreach (var item in source) document[item.Key] = ConvertDates(item.Value);
                return document;
            }
            if (value.IsArray)
            {
                var array = new BsonArray();
                foreach (var item in value.AsArray) array.Add(ConvertDates(item));
                return array;
            }
            return value;
        }
    }
}
