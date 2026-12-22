using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    internal partial class Snapshot
    {
        private int _compactDocumentHash;
        private CompactSampling _compactSampling;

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
            if (_compactSampling.Skip()) return false;
            _compactDocumentHash = document["_id"].GetHashCode();
            return !this.IsHopelessCompactAttempt(document);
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

        internal void ObserveCompactResult(bool useful) => _compactSampling.Observe(useful);
    }

    /// <summary>
    /// Resampling of scalar rows for compact storage. After <see cref="Misses"/> consecutive
    /// attempts that saved nothing, the next rows skip the attempt; each further unproductive run
    /// doubles the skip, up to <see cref="MaxSkip"/>. A useful attempt restores the first skip.
    /// This affects admission only: both encodings stay valid and readable.
    /// </summary>
    internal struct CompactSampling
    {
        internal const int Misses = 16, FirstSkip = 128, MaxSkip = 4096;
        private int _misses, _skip, _next;

        /// <summary>Whether this row skips the compact attempt.</summary>
        internal bool Skip()
        {
            if (_skip == 0) return false;
            _skip--;
            return true;
        }

        internal void Observe(bool useful)
        {
            if (useful)
            {
                _misses = 0;
                _next = 0;
            }
            else if (++_misses >= Misses)
            {
                _misses = 0;
                _skip = _next == 0 ? FirstSkip : _next;
                _next = System.Math.Min(_skip * 2, MaxSkip);
            }
        }
    }
}
