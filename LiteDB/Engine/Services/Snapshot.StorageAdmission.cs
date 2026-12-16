using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        private int _compactDocumentHash;
        private int _compactMisses;
        private int _compactBackoff;

        internal bool ShouldPrepareCompact(BsonDocument document, int bsonLength)
        {
            if (!CompactStorage || bsonLength < 64) return false;
            if (!IsScalar(document)) { _compactDocumentHash = document["_id"].GetHashCode(); return true; }
            // Field-name removal cannot justify copying a large scalar payload
            // when its maximum metadata saving is less than ten percent.
            if (bsonLength >= Constants.PAGE_SIZE &&
                document.Keys.Sum(key => StringEncoding.UTF8.GetByteCount(key) + 1) < bsonLength / 10) return false;
            // Periodically resample dynamic dictionaries instead of paying a full
            // shape-selection pass for every unique row. This affects admission only.
            if (_compactBackoff > 0) { _compactBackoff--; return false; }
            _compactDocumentHash = document["_id"].GetHashCode();
            return true;
        }

        // Same test as Values.Any(IsDocument || IsArray), without a closure and boxed
        // enumerator per inserted document.
        private static bool IsScalar(BsonDocument document)
        {
            if (document.RawValue is Dictionary<string, BsonValue> values)
            {
                foreach (var value in values.Values)
                    if (value.IsDocument || value.IsArray) return false;
                return true;
            }
            return !document.Values.Any(value => value.IsDocument || value.IsArray);
        }

        internal void ObserveCompactResult(bool useful)
        {
            if (useful) _compactMisses = 0;
            else if (++_compactMisses >= 16)
            {
                _compactMisses = 0;
                _compactBackoff = 128;
            }
        }
    }
}
