using System;
using LiteDB.Engine;

namespace LiteDB
{
    /// <summary>
    /// Type-erased view of a generated execution map, for callers that only hold a runtime instance.
    /// </summary>
    internal interface IGeneratedEntityMap
    {
        BsonDocument Serialize(object entity, GeneratedExecutionOptions options);
    }

    /// <summary>
    /// Provides statically authored document conversion for one source-generated entity type.
    /// </summary>
    /// <typeparam name="T">The exact entity type handled by this map.</typeparam>
    public sealed class GeneratedEntityMap<T> : IGeneratedEntityMap
    {
        private readonly Func<T, GeneratedExecutionOptions, BsonDocument> _serializeWithOptions;
        private readonly Func<BsonDocument, GeneratedExecutionOptions, T> _deserializeWithOptions;
        private readonly Func<GeneratedDocumentReader, GeneratedExecutionOptions, T> _read;

        /// <summary>
        /// Initializes an options-aware execution map emitted for a source-generated entity type.
        /// </summary>
        /// <param name="serialize">Creates a BSON document directly from a known entity instance and the supported mapper options.</param>
        /// <param name="deserialize">Creates a known entity instance directly from a BSON document and the supported mapper options.</param>
        public GeneratedEntityMap(
            Func<T, GeneratedExecutionOptions, BsonDocument> serialize,
            Func<BsonDocument, GeneratedExecutionOptions, T> deserialize)
        {
            Utils.Reachability.Sometimes("api:GeneratedEntityMap.GeneratedEntityMap");
            _serializeWithOptions = serialize ?? throw new ArgumentNullException(nameof(serialize));
            _deserializeWithOptions = deserialize ?? throw new ArgumentNullException(nameof(deserialize));
        }

        /// <summary>
        /// Initializes an execution map that can also create entities without a document in between. Only generated
        /// code should use it. Both ways must create the same entity from the same stored document.
        /// </summary>
        /// <param name="serialize">Creates a BSON document directly from a known entity instance and the supported mapper options.</param>
        /// <param name="deserialize">Creates a known entity instance directly from a BSON document and the supported mapper options.</param>
        /// <param name="fields">The BSON field names of the entity, distinct ignoring case. Their positions are the reader's field numbers.</param>
        /// <param name="read">Creates a known entity instance from the stored values of these fields. The reader is only valid during the call.</param>
        public GeneratedEntityMap(
            Func<T, GeneratedExecutionOptions, BsonDocument> serialize,
            Func<BsonDocument, GeneratedExecutionOptions, T> deserialize,
            string[] fields,
            Func<GeneratedDocumentReader, GeneratedExecutionOptions, T> read)
            : this(serialize, deserialize)
        {
            MappedFields = new MappedFields(fields ?? throw new ArgumentNullException(nameof(fields)));
            _read = read ?? throw new ArgumentNullException(nameof(read));
        }

        /// <summary>
        /// Initializes an execution map for an entity that holds other entities, which it can also create without
        /// documents in between. Only generated code should use it.
        /// </summary>
        /// <param name="serialize">Creates a BSON document directly from a known entity instance and the supported mapper options.</param>
        /// <param name="deserialize">Creates a known entity instance directly from a BSON document and the supported mapper options.</param>
        /// <param name="entities">The BSON field names of the entity, followed by those of every entity it can reach. Each list is distinct ignoring case.</param>
        /// <param name="nested">For each field of each of these entities, the position in <paramref name="entities"/> of the entity the field holds, directly or as items of arrays. 0 for all other fields.</param>
        /// <param name="read">Creates a known entity instance from the stored values of these fields. The reader is only valid during the call.</param>
        public GeneratedEntityMap(
            Func<T, GeneratedExecutionOptions, BsonDocument> serialize,
            Func<BsonDocument, GeneratedExecutionOptions, T> deserialize,
            string[][] entities,
            int[][] nested,
            Func<GeneratedDocumentReader, GeneratedExecutionOptions, T> read)
            : this(serialize, deserialize)
        {
            MappedFields = MappedFields.Create(
                entities ?? throw new ArgumentNullException(nameof(entities)),
                nested ?? throw new ArgumentNullException(nameof(nested)));
            _read = read ?? throw new ArgumentNullException(nameof(read));
        }

        /// <summary>What to ask the engine for, or null when this map only reads documents.</summary>
        internal MappedFields MappedFields { get; }

        /// <summary>
        /// Set for LiteDB's own models, whose maps fix every field name and therefore do not depend on naming
        /// conventions, member callbacks, or type registrations of the mapper they are registered with.
        /// </summary>
        internal bool IsConfigurationIndependent { get; set; }

        BsonDocument IGeneratedEntityMap.Serialize(object entity, GeneratedExecutionOptions options) =>
            this.Serialize((T)entity, options);

        internal BsonDocument Serialize(T entity, GeneratedExecutionOptions options) =>
            _serializeWithOptions(entity, options);

        /// <summary>Create an entity from a query result: a document, or a row this map asked for.</summary>
        internal T Deserialize(BsonDocument document, GeneratedExecutionOptions options) =>
            document is MappedRow row ? row.Map(_read, options) : _deserializeWithOptions(document, options);
    }
}
