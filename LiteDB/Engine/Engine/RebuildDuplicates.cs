using System;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Decides which documents of a LiteDB v4 datafile enter the upgraded file (#2823). v4 files can hold the same _id
    /// twice, or keys that are equal in the collation of the new file only ("azAZ09" and "azaz09"). The first copy the
    /// reader returns is kept, every other copy is handed to the report with its content.
    /// </summary>
    internal class RebuildDuplicates
    {
        /// <summary>
        /// A deeper document is reported as BSON bytes: inside the report it could pass the nesting limit of the reader.
        /// </summary>
        private const int MAX_REPORTED_NESTING_DEPTH = 100;

        private const string FILES = "_files";
        private const string CHUNKS = "_chunks";

        private readonly TransactionService _transaction;
        private readonly Collation _collation;
        private readonly uint _maxItemsCount;
        private readonly Action<FileReaderError> _report;

        public RebuildDuplicates(TransactionService transaction, Collation collation, uint maxItemsCount, Action<FileReaderError> report)
        {
            _transaction = transaction;
            _collation = collation;
            _maxItemsCount = maxItemsCount;
            _report = report;
        }

        /// <summary>
        /// Import order: an existing report first, so new report rows continue its ids; then stored files before their
        /// chunks, because the kept file decides which chunks belong to it.
        /// </summary>
        public static int GetOrder(string collection) =>
            collection.Equals(RebuildOptions.ERRORS_COLLECTION, StringComparison.OrdinalIgnoreCase) ? 0 :
            collection.Equals(FILES, StringComparison.OrdinalIgnoreCase) ? 1 : 2;

        /// <summary>
        /// Returns false, after reporting it, for a document that must not be inserted
        /// </summary>
        public bool Accept(Snapshot snapshot, IndexService indexer, DataService data, BsonDocument doc)
        {
            if (!doc.TryGetValue("_id", out var id)) return true;

            var keptFile = this.FindOtherFile(snapshot.CollectionName, id);

            if (keptFile != null)
            {
                this.Report(snapshot.CollectionName, id, null, doc,
                    $"Chunk of the stored file '{id["f"].AsString}' was not imported, because this file is a duplicate of the kept file '{keptFile}'.");

                return false;
            }

            var node = indexer.Find(snapshot.CollectionPage.PK, id, false, Query.Ascending);

            if (node == null) return true;

            var keptId = node.Key;
            var identical = this.IsStored(data, node.DataBlock, doc);

            this.Report(snapshot.CollectionName, id, keptId, identical ? null : doc,
                $"Duplicate _id {id} in collection '{snapshot.CollectionName}': this copy was not imported. " +
                (identical ? "It is identical to the kept document." : $"The kept document has the _id {keptId} and other content."));

            return false;
        }

        /// <summary>
        /// Make an index unique that was created as an ordinary one. If the documents do not allow it the index stays
        /// ordinary: documents with different _id values are different records, so none of them is dropped for it.
        /// </summary>
        public void RestoreUnique(Snapshot snapshot, IndexService indexer, string name)
        {
            var index = snapshot.CollectionPage.GetCollectionIndex(name);
            string reason = null;

            if (index.BsonExpr.IsScalar == false)
            {
                reason = "it has several keys per document";
            }
            else
            {
                BsonValue previous = null;
                BsonValue first = null;
                var repeated = 0;

                // equal keys are neighbours in the index
                foreach (var node in indexer.FindAll(index, Query.Ascending))
                {
                    var key = node.Key;

                    if (previous != null && _collation.Equals(previous, key))
                    {
                        first = first ?? key;
                        repeated++;
                    }

                    previous = key;

                    _transaction.Safepoint();
                }

                if (repeated > 0) reason = $"{repeated} documents repeat the key of another document, first {first}";
            }

            if (reason == null)
            {
                snapshot.CollectionPage.UpdateCollectionIndex(name).Unique = true;
                return;
            }

            _report(new FileReaderError
            {
                Origin = FileOrigin.Data,
                PageType = PageType.Index,
                Collection = snapshot.CollectionName,
                Message = $"Unique index '{name}' of collection '{snapshot.CollectionName}' was imported as an index with duplicate keys, because {reason}. No document was dropped.",
                Exception = new LiteException(LiteException.INDEX_DUPLICATE_KEY, $"Duplicate keys in unique index '{name}'.")
            });
        }

        /// <summary>
        /// For a chunk whose file lost against another spelling of its id, returns the id of the kept file
        /// </summary>
        private string FindOtherFile(string collection, BsonValue id)
        {
            if (!collection.Equals(CHUNKS, StringComparison.OrdinalIgnoreCase) || !id.IsDocument || !id["f"].IsString) return null;

            var files = _transaction.CreateSnapshot(LockMode.Read, FILES, false);

            if (files.CollectionPage == null) return null;

            var indexer = new IndexService(files, _collation, _maxItemsCount);
            var node = indexer.Find(files.CollectionPage.PK, id["f"], false, Query.Ascending);

            if (node == null || !node.Key.IsString) return null;

            var kept = node.Key.AsString;

            return string.Equals(kept, id["f"].AsString, StringComparison.Ordinal) ? null : kept;
        }

        private bool IsStored(DataService data, PageAddress dataBlock, BsonDocument doc)
        {
            using (var reader = new BufferReader(data.Read(dataBlock)))
            {
                var stored = data.ReadDocument(reader, null, false, dataBlock).GetValue();

                return BsonSerializer.Serialize(stored).SequenceEqual(BsonSerializer.Serialize(doc));
            }
        }

        private void Report(string collection, BsonValue id, BsonValue keptId, BsonDocument doc, string message)
        {
            _report(new FileReaderError
            {
                Origin = FileOrigin.Data,
                PageType = PageType.Data,
                Collection = collection,
                DocumentId = id,
                KeptId = keptId,
                Document = doc == null || GetDepth(doc) <= MAX_REPORTED_NESTING_DEPTH ? doc : (BsonValue)BsonSerializer.Serialize(doc),
                Message = message,
                Exception = LiteException.IndexDuplicateKey("_id", id)
            });
        }

        private static int GetDepth(BsonValue value)
        {
            var children =
                value.IsDocument ? value.AsDocument.Values :
                value.IsArray ? value.AsArray : Enumerable.Empty<BsonValue>();

            return value.IsDocument || value.IsArray ? 1 + children.Select(GetDepth).DefaultIfEmpty().Max() : 0;
        }
    }
}
