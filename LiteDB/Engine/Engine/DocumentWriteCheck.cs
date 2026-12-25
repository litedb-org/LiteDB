using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// Refuses a document that could be written but not read back, before the engine changes anything for it.
    /// Insert, Update and Upsert (and with them bulk writes, SQL and SELECT INTO) run it on each document.
    /// Rebuild and upgrade copy documents of older versions without it.
    /// </summary>
    internal static class DocumentWriteCheck
    {
        /// <summary>
        /// Visits every value of <paramref name="document"/> at any depth. Throws an ordinary
        /// <see cref="LiteException"/>, which rolls the transaction back and leaves the engine running.
        /// </summary>
        public static void Validate(BsonDocument document) => VisitDocument(document, 1);

        /// <summary>Whether more than <paramref name="containers"/> documents and arrays are nested, this one included.</summary>
        public static bool IsDeeperThan(BsonValue value, int containers)
        {
            if (value == null || !(value.IsDocument || value.IsArray)) return false;
            if (containers == 0) return true;

            var children = value.IsDocument ? value.AsDocument.Values : (IEnumerable<BsonValue>)value.AsArray;

            foreach (var child in children)
            {
                if (IsDeeperThan(child, containers - 1)) return true;
            }

            return false;
        }

        private static void VisitValue(BsonValue value, int containerDepth)
        {
            switch (value.Type)
            {
                case BsonType.Document:
                    VisitDocument(value.AsDocument, containerDepth + 1);
                    break;

                case BsonType.Array:
                    VisitArray(value.AsArray, containerDepth + 1);
                    break;
            }
        }

        private static void VisitDocument(BsonDocument document, int containerDepth)
        {
            RequireDepth(containerDepth);

            foreach (var element in document.RawValue)
            {
                VisitValue(element.Value, containerDepth);
            }
        }

        private static void VisitArray(BsonArray array, int containerDepth)
        {
            RequireDepth(containerDepth);

            var items = array.RawValue;

            for (var i = 0; i < items.Count; i++)
            {
                VisitValue(items[i], containerDepth);
            }
        }

        // The root document counts as the first container, as in BufferReader. This also ends circular references.
        private static void RequireDepth(int containerDepth)
        {
            if (containerDepth > BufferReader.MAX_BSON_NESTING_DEPTH)
            {
                throw LiteException.DocumentNestingLimit(BufferReader.MAX_BSON_NESTING_DEPTH);
            }
        }
    }
}
