using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using LiteDB.Utils;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Implement an IEnumerable document cache that read data first time and store in memory/disk cache
    /// Used in GroupBy operation and MUST read all IEnumerable source before dispose because are need be linear from main resultset
    /// </summary>
    internal class DocumentCacheEnumerable : IEnumerable<BsonDocument>, IDisposable
    {
        private IEnumerator<BsonDocument> _enumerator;

        private readonly List<PageAddress> _cache = new List<PageAddress>();
        private readonly IDocumentLookup _lookup;
        private readonly Action _safepoint;

        /// <summary>
        /// Read the source to its end when disposed
        /// </summary>
        public bool DrainOnDispose { get; set; }

        public DocumentCacheEnumerable(IEnumerable<BsonDocument> source, IDocumentLookup lookup, Action safepoint = null, bool drainOnDispose = true)
        {
            _enumerator = source.GetEnumerator();
            _lookup = lookup;
            _safepoint = safepoint ?? (() => { });
            this.DrainOnDispose = drainOnDispose;
        }

        public void Dispose() => this.Dispose(this.DrainOnDispose);

        /// <summary>End after <paramref name="failure"/>, which the caller throws: nothing more is read (#2803).</summary>
        public void Abandon(Exception failure)
        {
            try { this.Dispose(false); }
            catch (Exception cleanup) { failure.Attach(SecondaryFailure.QueryRelease, cleanup); }
        }

        private void Dispose(bool drain)
        {
            var enumerator = _enumerator;
            _enumerator = null;
            _cache.Clear();

            if (enumerator == null) return;

            try
            {
                // Group replay must advance to the next group. An aggregate
                // owns the entire source and can instead stop immediately.
                if (drain)
                {
                    while (enumerator.MoveNext()) { }
                }
            }
            finally
            {
                enumerator.Dispose();
            }
        }

        public IEnumerator<BsonDocument> GetEnumerator()
        {
            // https://stackoverflow.com/a/34633464/3286260

            // the index of the current item in the cache.
            var index = 0;

            // enumerate the _cache first
            for (; index < _cache.Count; index++)
            {
                var rawId = _cache[index];

                yield return _lookup.Load(rawId);
                _safepoint();
            }

            // continue enumeration of the original _enumerator, until it is finished. 
            // this adds items to the cache and increment 
            for (; _enumerator != null && _enumerator.MoveNext(); index++)
            {
                var current = _enumerator.Current;

                ENSURE(current.RawId.IsEmpty == false, "rawId must have a valid value");

                _cache.Add(current.RawId);

                yield return current;
            }

            if (_enumerator != null)
            {
                _enumerator.Dispose();
                _enumerator = null;
            }

            // other users of the same instance of DocumentEnumerable
            // can add more items to the cache, so we need to enumerate them as well
            for (; index < _cache.Count; index++)
            {
                var rawId = _cache[index];
            
                yield return _lookup.Load(rawId);
                _safepoint();
            }
        }

        IEnumerator IEnumerable.GetEnumerator()
        {
            return this.GetEnumerator();
        }
    }
}
