using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        // A read-only stand-in while the collection has no schemas: Select never changes a catalog
        // when the caller supplies the admission test.
        private static readonly SchemaCatalog NoSchemas = new SchemaCatalog();

        /// <summary>
        /// Recognise a scalar document that compact storage is certain to reject because it saves too little,
        /// before anything is encoded. The rejected attempt is still recorded exactly as a real one: the shape
        /// is observed and the sampling counts a miss, because both decide how later documents are stored.
        /// </summary>
        private bool IsHopelessCompactAttempt(BsonDocument document)
        {
            // Every BsonDocument constructor stores a case-insensitive dictionary of this type.
            var values = (Dictionary<string, BsonValue>)document.RawValue;

            if (CanCompactSaveEnough(values)) return false;

            var fields = new string[values.Count];
            var count = 0;

            // Same names in the same order as GetElements, which the encoder uses.
            if (values.ContainsKey("_id")) fields[count++] = "_id";

            foreach (var field in values)
            {
                if (!field.Key.Equals("_id", StringComparison.OrdinalIgnoreCase)) fields[count++] = field.Key;
            }

            var catalog = _collectionPage.SchemaRoot == uint.MaxValue ? NoSchemas : this.Schemas;

            // Select reports a shape only when no stored schema matches it. Refusing every shape here
            // keeps it from building a schema that this document could not use anyway.
            catalog.Select(fields, new List<StorageSchema>(), hash =>
            {
                this.ObserveShape(hash);
                return false;
            });

            this.ObserveCompactResult(false);
            return true;
        }

        /// <summary>
        /// Upper bound of what compact storage can save on a scalar document, compared with what it must save.
        /// </summary>
        /// <remarks>
        /// BSON needs 5 bytes, and per field 1 type byte, the name, its terminator and the value; strings and
        /// binaries add 1 byte that compact storage does not have, Guids add 5. A compact scalar document
        /// always references a schema. It needs 22 bytes (magic, version, flags, length, schema id and
        /// fingerprint), one presence bit for each schema field, and per field 1 type byte and the value.
        /// PrepareWrite accepts it only when it is more than 8 bytes smaller, so names and extras must exceed
        /// 22 + 8 - 5 = 25 bytes plus the presence bits. A schema has at least the fields of the document.
        /// </remarks>
        private static bool CanCompactSaveEnough(Dictionary<string, BsonValue> fields)
        {
            var required = 25 + (fields.Count + 7) / 8;
            var saved = 0;

            foreach (var field in fields)
            {
                saved += StringEncoding.UTF8.GetByteCount(field.Key) + 1;

                switch (field.Value.Type)
                {
                    case BsonType.String:
                    case BsonType.Binary: saved += 1; break;
                    case BsonType.Guid: saved += 5; break;
                }

                if (saved > required) return true;
            }

            return false;
        }
    }
}
