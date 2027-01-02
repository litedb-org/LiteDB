using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal partial class BufferWriter
    {
        /// <summary>
        /// Write all fields in the order of <see cref="BsonDocument.GetElements"/>: "_id" first (if exists),
        /// then all others as they were added. Reads the dictionary directly to avoid three iterators for
        /// each document and sub document.
        /// </summary>
        private void WriteElements(BsonDocument document)
        {
            // Every BsonDocument constructor stores a dictionary of this type.
            var fields = (Dictionary<string, BsonValue>)document.RawValue;

            if (fields.TryGetValue("_id", out var id))
            {
                this.WriteElement("_id", id);
            }

            foreach (var field in fields)
            {
                if (field.Key.Equals("_id", StringComparison.OrdinalIgnoreCase)) continue;

                this.WriteElement(field.Key, field.Value);
            }
        }
    }
}
