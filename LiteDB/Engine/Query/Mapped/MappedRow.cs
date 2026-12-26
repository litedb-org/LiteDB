using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Carries the mapped fields of one document from the engine to the generated collection that asked for them.
    /// It is a document only to pass through the pipeline: it has no elements and never reaches the user.
    /// A query reuses its row, so the collection maps each one before it moves on.
    /// </summary>
    internal sealed class MappedRow : BsonDocument
    {
        // Never written to: only the engine and the generated collection hold rows.
        private static readonly Dictionary<string, BsonValue> NoElements = new Dictionary<string, BsonValue>();

        private readonly GeneratedDocumentReader _reader;

        internal MappedRow(MappedFields fields) : base(NoElements, true)
        {
            Slots = new MappedValues(fields);
            _reader = new GeneratedDocumentReader(Slots);
        }

        internal MappedValues Slots { get; }

        /// <summary>
        /// User code is reading this row. A property setter can move the same query on, so the lookup must
        /// not reuse the row meanwhile.
        /// </summary>
        internal bool InUse => _reader.Active;

        /// <summary>
        /// Create the entity. This runs its constructor and property setters, so it must be called by the
        /// collection, never inside the engine, which would take their exceptions for its own.
        /// </summary>
        internal T Map<T>(Func<GeneratedDocumentReader, GeneratedExecutionOptions, T> read, GeneratedExecutionOptions options)
        {
            _reader.Active = true;
            try { return read(_reader, options); }
            finally { _reader.Active = false; }
        }
    }
}
