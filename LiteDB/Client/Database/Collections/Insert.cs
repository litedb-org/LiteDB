using System;
using System.Collections.Generic;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB
{
    public partial class LiteCollection<T>
    {
        /// <summary>
        /// Insert a new entity to this collection. Document Id must be a new value in collection - Returns document Id
        /// </summary>
        public BsonValue Insert(T entity)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));

            var doc = this.ToDocument(entity);

            _engine.Insert(_collection, CollectionOperations.WithGeneratedId(entity, doc, _id, _autoId), _autoId);

            return doc["_id"];
        }

        /// <summary>
        /// Insert a new document to this collection using passed id value.
        /// </summary>
        public void Insert(BsonValue id, T entity)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));
            if (id == null || id.IsNull) throw new ArgumentNullException(nameof(id));

            var doc = this.ToDocument(entity);

            doc["_id"] = id;

            _engine.Insert(_collection, new [] { doc }, _autoId);
        }

        /// <summary>
        /// Insert an array of new documents to this collection. Document Id must be a new value in collection. Can be set buffer size to commit at each N documents
        /// </summary>
        public int Insert(IEnumerable<T> entities)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));

            return _engine.Insert(_collection, this.GetBsonDocs(entities), _autoId);
        }

        /// <summary>
        /// Implements bulk insert documents in a collection. Usefull when need lots of documents.
        /// </summary>
        [Obsolete("Use normal Insert()")]
        public int InsertBulk(IEnumerable<T> entities, int batchSize = 5000)
        {
            if (entities == null) throw new ArgumentNullException(nameof(entities));

            return _engine.Insert(_collection, this.GetBsonDocs(entities), _autoId);
        }

        /// <summary>The document of a single entity, made before the statement. A failure is still one of this call (#2803).</summary>
        private BsonDocument ToDocument(T entity)
        {
            try { return _mapper.ToDocument(entity); }
            catch (Exception error) { _engine.Report(error); throw; }
        }

        /// <summary>
        /// Convert each T document in a BsonDocument, setting autoId for each one. The end of the documents is left
        /// to the statement, so that it does not hide why one could not be converted (#2803).
        /// </summary>
        private IEnumerable<BsonDocument> GetBsonDocs(IEnumerable<T> documents) =>
            new ConvertedInput<T, BsonDocument>(documents, document =>
                CollectionOperations.WithGeneratedId(document, _mapper.ToDocument(document), _id, _autoId));
    }
}
