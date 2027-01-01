using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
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
        private readonly Func<BsonDocument, ContentV7> _getOriginal;

        // indexes that no imported document prevents so far, with their expressions
        private readonly List<KeyValuePair<IndexInfo, BsonExpression>> _indexes = new List<KeyValuePair<IndexInfo, BsonExpression>>();

        private BsonValue _highestId = BsonValue.MinValue;
        private bool _hasLastDate;

        // imported documents that have other copies, so that each is read once
        private readonly Dictionary<PageAddress, KeptDocument> _kept = new Dictionary<PageAddress, KeptDocument>();

        public RebuildDuplicates(TransactionService transaction, Snapshot snapshot, IndexService indexer, DataService data,
            Collation collation, uint maxItemsCount, IEnumerable<IndexInfo> indexes, Action<FileReaderError> report, Func<BsonDocument, ContentV7> getOriginal)
        {
            _transaction = transaction;
            _snapshot = snapshot;
            _indexer = indexer;
            _data = data;
            _collation = collation;
            _maxItemsCount = maxItemsCount;
            _report = report;
            _getOriginal = getOriginal;

            foreach (var index in indexes)
            {
                // report rows can have any content, so an index could refuse one of them and stop the upgrade
                if (IsName(_snapshot.CollectionName, RebuildOptions.ERRORS_COLLECTION))
                {
                    this.ReportMissing(index.Name, "because this report is added to the collection", new LiteException(0, "The report cannot have indexes."));
                }
                else
                {
                    _indexes.Add(new KeyValuePair<IndexInfo, BsonExpression>(index, BsonExpression.Create(index.Expression)));
                }
            }
        }

        /// <summary>
        /// The indexes that can be created for all documents that were accepted. The caller creates each one before it
        /// asks for the next.
        /// </summary>
        public IEnumerable<IndexInfo> GetIndexes()
        {
            foreach (var index in _indexes)
            {
                // an expression can be longer than in v4
                if (_snapshot.CollectionPage.HasSpaceForIndex(index.Key.Name, index.Value.ExactSource))
                {
                    yield return index.Key;
                }
                else
                {
                    this.ReportMissing(index.Key.Name, "because the collection has no more space for indexes", new LiteException(0, "No more space for indexes."));
                }
            }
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
        /// Type of the _id of report rows that are added to the report of an earlier upgrade or rebuild
        /// </summary>
        public static BsonAutoId GetReportId(LiteEngine engine, int count)
        {
            var query = new Query { Limit = 1 };

            query.OrderBy.Add(new QueryOrder(BsonExpression.Create("$._id"), Query.Descending));

            using (var reader = engine.Query(RebuildOptions.ERRORS_COLLECTION, query))
            {
                if (!reader.Read()) return BsonAutoId.Int32;

                // a generated number follows the last _id, so that one must leave enough of them
                var last = reader.Current["_id"];

                return last.IsInt32 && last.AsInt32 < int.MaxValue - count ? BsonAutoId.Int32 : BsonAutoId.ObjectId;
            }
        }

        /// <summary>
        /// Leave out, after reporting it, each index that cannot be created with this document. v4 accepts some keys that
        /// the new file does not, such as MinValue. A failure while the index is created would stop the upgrade.
        /// </summary>
        public void CheckIndexes(BsonDocument doc)
        {
            if (_indexes.Count == 0) return;

            // the index will read the stored document, with dates in UTC or in local time
            var bytes = BsonSerializer.Serialize(doc);
            var stored = new BsonDocument[2];

            for (var i = _indexes.Count - 1; i >= 0; i--)
            {
                var kind = IndexDateKind.IsIrrelevant(_indexes[i].Value) ? 1 : 0;

                stored[kind] = stored[kind] ?? BsonSerializer.DeserializeStored(bytes, utcDate: kind == 1);

                var error = this.FindReasonAgainstIndex(_indexes[i].Value, stored[kind]);

                if (error == null) continue;

                var name = _indexes[i].Key.Name;

                _indexes.RemoveAt(i);

                this.ReportMissing(name, $"because the document with _id {doc["_id"]} has no valid key for it ({error.Message.TrimEnd('.')})", error);
            }
        }

        private Exception FindReasonAgainstIndex(BsonExpression expression, BsonDocument doc)
        {
            try
            {
                foreach (var key in expression.GetIndexKeys(doc, _collation))
                {
                    IndexService.CheckKey(key, IndexNode.GetKeyLength(key, true));
                }

                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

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

            var node = this.FindKept(id);

            if (node == null) return true;

            var kept = this.GetKept(node.DataBlock);
            var keptId = kept.Id;

            // a copy that lost a field is not what the file had, so its content is reported in any case
            var identical = _getOriginal(doc) == null && kept.Hash.SequenceEqual(GetHash(BsonSerializer.Serialize(doc)));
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

        private IndexNode FindKept(BsonValue id)
        {
            var isLastDate = id.IsDateTime && id.AsDateTime == DateTime.MaxValue;

            // an index returns the last date without a kind. In a time zone other than UTC it is equal only to such a value.
            var key = isLastDate ? new BsonValue(DateTime.MaxValue) : id;

            // Documents mostly come in the order of their _id, so most of them need no search. In documents and arrays, the
            // index compares dates in local time, where the first and the last ones can be equal or in another order.
            if (key.CompareTo(_highestId, _collation) > 0 && (_highestId.IsMinValue || (key.IsDocument || key.IsArray) == false))
            {
                _highestId = key;
                _hasLastDate |= isLastDate;
                return null;
            }

            var pk = _snapshot.CollectionPage.PK;
            var node = _indexer.Find(pk, key, false, Query.Ascending);

            // east of UTC the last date is not in its place if another date of the last day is there
            if (node == null && _hasLastDate && isLastDate)
            {
                node = _indexer.FindAll(pk, Query.Descending).FirstOrDefault(x => x.Key.IsDateTime && x.Key.AsDateTime == DateTime.MaxValue);
            }

            _hasLastDate |= isLastDate;

            return node;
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

            this.ReportIndex($"Unique index '{name}' of collection '{_snapshot.CollectionName}' was imported as an index with duplicate keys, because {reason}. No document was dropped. `EnsureIndex` with `unique: true` can fail for it.",
                new LiteException(LiteException.INDEX_DUPLICATE_KEY, $"Index '{name}' cannot be unique."));
        }

        private void ReportMissing(string name, string reason, Exception exception) =>
            this.ReportIndex($"Index '{name}' of collection '{_snapshot.CollectionName}' was not created, {reason}. No document was dropped.", exception);

        private void ReportIndex(string message, Exception exception) => _report(new FileReaderError
        {
            Origin = FileOrigin.Data,
            PageType = PageType.Index,
            Collection = _snapshot.CollectionName,
            Message = message,
            Exception = exception
        });

        private string FindReasonAgainstUnique(CollectionIndex index)
        {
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

        private KeptDocument GetKept(PageAddress dataBlock)
        {
            if (_kept.TryGetValue(dataBlock, out var kept)) return kept;

            // In local time, two dates in the repeated hour at the end of daylight saving would become equal. The key in
            // the index has local time in documents and arrays, so the _id comes from here as well.
            using (var reader = new BufferReader(_data.Read(dataBlock), true))
            {
                var doc = _data.ReadDocument(reader, null, true, dataBlock).GetValue();

                return _kept[dataBlock] = new KeptDocument { Id = doc["_id"], Hash = GetHash(BsonSerializer.Serialize(doc)) };
            }
        }

        private static byte[] GetHash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
        }

        private sealed class KeptDocument
        {
            public BsonValue Id;
            public byte[] Hash;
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
                return;
            }

            var original = _getOriginal(doc);

            if (original != null)
            {
                message += $" It has fields whose names differ only in case (`{ReportV7.Shorten(original.LostField)}`). This version reads one of them, so the report has the original BSON bytes.";
            }

            if (original != null || doc.GetBytesCount(true) > MAX_REPORTED_SIZE)
            {
                var bytes = original?.Bytes.Data ?? BsonSerializer.Serialize(doc);
                var parts = (bytes.Length + MAX_REPORTED_SIZE - 1) / MAX_REPORTED_SIZE;

                for (var part = 0; part < parts; part++)
                {
                    var start = part * MAX_REPORTED_SIZE;
                    var content = new byte[Math.Min(MAX_REPORTED_SIZE, bytes.Length - start)];

                    Buffer.BlockCopy(bytes, start, content, 0, content.Length);

                    if (parts == 1) add(content);
                    else add(content, part + 1, parts);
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
