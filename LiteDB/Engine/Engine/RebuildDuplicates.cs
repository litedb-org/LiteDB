using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Decides which documents of a LiteDB v4 collection enter the upgraded file (#2823). v4 files can hold the same _id
    /// twice, or keys that are equal in the collation of the new file only ("azAZ09" and "azaz09"). The first copy the
    /// reader returns is kept, every other copy is handed to the report with its content.
    /// </summary>
    internal class RebuildDuplicates
    {
        /// <summary>
        /// A deeper document is reported as BSON bytes: inside the report it could pass the nesting limit of the reader.
        /// </summary>
        private const int MAX_REPORTED_NESTING_DEPTH = 100;

        /// <summary>
        /// A larger document is reported as BSON bytes in several parts. The other fields of a report, which hold the
        /// _id up to four times, need the rest of the document limit.
        /// </summary>
        internal const int MAX_REPORTED_SIZE = MAX_DOCUMENT_SIZE - 64 * 1024;

        private const string FILES = "_files";
        private const string CHUNKS = "_chunks";

        private readonly TransactionService _transaction;
        private readonly Snapshot _snapshot;
        private readonly IndexService _indexer;
        private readonly DataService _data;
        private readonly Collation _collation;
        private readonly uint _maxItemsCount;
        private readonly Action<FileReaderError> _report;

        private BsonValue _highestId = BsonValue.MinValue;

        public RebuildDuplicates(TransactionService transaction, Snapshot snapshot, IndexService indexer, DataService data,
            Collation collation, uint maxItemsCount, Action<FileReaderError> report)
        {
            _transaction = transaction;
            _snapshot = snapshot;
            _indexer = indexer;
            _data = data;
            _collation = collation;
            _maxItemsCount = maxItemsCount;
            _report = report;
        }

        /// <summary>
        /// All collections, with the stored files before their chunks: the kept file decides which chunks belong to it
        /// </summary>
        public static IEnumerable<string> GetCollections(IFileReader reader)
        {
            var collections = reader.GetCollections().ToList();
            var files = collections.FindIndex(x => IsName(x, FILES));
            var chunks = collections.FindIndex(x => IsName(x, CHUNKS));

            if (chunks >= 0 && files > chunks)
            {
                var name = collections[files];
                collections.RemoveAt(files);
                collections.Insert(chunks, name);
            }

            foreach (var collection in collections) yield return collection;

            // The v7 reader reports what no collection returned at the end of an enumeration that follows the documents
            foreach (var _ in reader.GetCollections()) { }
        }

        /// <summary>
        /// Type of the _id of report rows. A v4 file can have a collection with the name of the report, with any _id.
        /// </summary>
        public static BsonAutoId GetReportId(IFileReader reader) =>
            reader.GetCollections().Any(x => IsName(x, RebuildOptions.ERRORS_COLLECTION)) ? BsonAutoId.ObjectId : BsonAutoId.Int32;

        /// <summary>
        /// Returns false, after reporting it, for a document that must not be inserted
        /// </summary>
        public bool Accept(BsonDocument doc)
        {
            if (!doc.TryGetValue("_id", out var id))
            {
                // the engine will create an _id that is not known here
                _highestId = BsonValue.MaxValue;
                return true;
            }

            var keptFile = this.FindOtherFile(id);

            if (keptFile != null)
            {
                this.Report(id, null, doc,
                    $"This chunk was not imported: it belongs to the stored file '{id["f"].AsString}', but the kept file is '{keptFile}'.");

                return false;
            }

            // documents mostly come in the order of their _id, so most of them need no search
            if (id.CompareTo(_highestId, _collation) > 0)
            {
                _highestId = id;
                return true;
            }

            var node = _indexer.Find(_snapshot.CollectionPage.PK, id, false, Query.Ascending);

            if (node == null) return true;

            var keptId = node.Key;
            var identical = this.IsStored(node.DataBlock, doc);
            var message = $"Duplicate _id {id} in collection '{_snapshot.CollectionName}': this copy was not imported. " +
                (identical ? "It is identical to the kept document." : $"The kept document has the _id {keptId} and other content.");

            if (!identical && IsName(_snapshot.CollectionName, FILES) && keptId.IsString && id.IsString &&
                string.Equals(keptId.AsString, id.AsString, StringComparison.Ordinal))
            {
                message += " Check the content of the kept file: the chunks of both files have the same ids.";
            }

            this.Report(id, keptId, identical ? null : doc, message);

            return false;
        }

        /// <summary>
        /// Make an index unique that was created as an ordinary one. If the documents do not allow it the index stays
        /// ordinary: documents with different _id values are different records, so none of them is dropped for it.
        /// </summary>
        public void RestoreUnique(string name)
        {
            var collectionPage = _snapshot.CollectionPage;
            var reason = this.FindReasonAgainstUnique(collectionPage.GetCollectionIndex(name));

            if (reason == null)
            {
                collectionPage.UpdateCollectionIndex(name).Unique = true;
                return;
            }

            _report(new FileReaderError
            {
                Origin = FileOrigin.Data,
                PageType = PageType.Index,
                Collection = _snapshot.CollectionName,
                Message = $"Unique index '{name}' of collection '{_snapshot.CollectionName}' was imported as an index with duplicate keys, because {reason}. No document was dropped.",
                Exception = new LiteException(LiteException.INDEX_DUPLICATE_KEY, $"Index '{name}' cannot be unique.")
            });
        }

        private string FindReasonAgainstUnique(CollectionIndex index)
        {
            if (IsName(_snapshot.CollectionName, RebuildOptions.ERRORS_COLLECTION)) return "this report is added to the collection";
            if (index.BsonExpr.IsScalar == false) return "it has several keys per document";

            BsonValue previous = null;
            BsonValue first = null;
            var repeated = 0;

            // equal keys are neighbours in the index
            foreach (var node in _indexer.FindAll(index, Query.Ascending))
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

            return repeated == 0 ? null : $"{repeated} of its entries repeat a key, first {first}";
        }

        /// <summary>
        /// For a chunk whose file is not the kept one but another spelling of its id, returns the id of the kept file
        /// </summary>
        private string FindOtherFile(BsonValue id)
        {
            if (!IsName(_snapshot.CollectionName, CHUNKS) || !id.IsDocument || !id["f"].IsString) return null;

            var files = _transaction.CreateSnapshot(LockMode.Read, FILES, false);

            if (files.CollectionPage == null) return null;

            var indexer = new IndexService(files, _collation, _maxItemsCount);
            var node = indexer.Find(files.CollectionPage.PK, id["f"], false, Query.Ascending);

            if (node == null || !node.Key.IsString) return null;

            var kept = node.Key.AsString;

            return string.Equals(kept, id["f"].AsString, StringComparison.Ordinal) ? null : kept;
        }

        private bool IsStored(PageAddress dataBlock, BsonDocument doc)
        {
            using (var reader = new BufferReader(_data.Read(dataBlock)))
            {
                var stored = _data.ReadDocument(reader, null, false, dataBlock).GetValue();

                return BsonSerializer.Serialize(stored).SequenceEqual(BsonSerializer.Serialize(doc));
            }
        }

        private void Report(BsonValue id, BsonValue keptId, BsonDocument doc, string message)
        {
            void add(BsonValue content, int? part = null, int? parts = null) => _report(new FileReaderError
            {
                Origin = FileOrigin.Data,
                PageType = PageType.Data,
                Collection = _snapshot.CollectionName,
                DocumentId = id,
                KeptId = keptId,
                Document = content,
                Part = part,
                Parts = parts,
                Message = message,
                Exception = LiteException.IndexDuplicateKey("_id", id)
            });

            if (doc == null)
            {
                add(null);
            }
            else if (doc.GetBytesCount(true) > MAX_REPORTED_SIZE)
            {
                var bytes = BsonSerializer.Serialize(doc);
                var parts = (bytes.Length + MAX_REPORTED_SIZE - 1) / MAX_REPORTED_SIZE;

                for (var part = 0; part < parts; part++)
                {
                    var start = part * MAX_REPORTED_SIZE;
                    var content = new byte[Math.Min(MAX_REPORTED_SIZE, bytes.Length - start)];

                    Buffer.BlockCopy(bytes, start, content, 0, content.Length);

                    add(content, part + 1, parts);
                }
            }
            else
            {
                add(GetDepth(doc) > MAX_REPORTED_NESTING_DEPTH ? BsonSerializer.Serialize(doc) : (BsonValue)doc);
            }
        }

        private static bool IsName(string collection, string name) => collection.Equals(name, StringComparison.OrdinalIgnoreCase);

        private static int GetDepth(BsonValue value)
        {
            var children =
                value.IsDocument ? value.AsDocument.Values :
                value.IsArray ? value.AsArray : Enumerable.Empty<BsonValue>();

            return value.IsDocument || value.IsArray ? 1 + children.Select(GetDepth).DefaultIfEmpty().Max() : 0;
        }
    }
}
