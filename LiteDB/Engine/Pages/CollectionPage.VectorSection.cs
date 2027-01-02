using System;
using System.Collections.Generic;
using System.Linq;
using LiteDB.Vector;

namespace LiteDB.Engine
{
    internal partial class CollectionPage
    {
        // Indexes without usable metadata, and the failed check with its page; null when healthy.
        private string[] _damagedVectorIndexes;
        private string _vectorMetadataFault;

        // The primary key is never one: with that type its entry is damaged, which PK reports
        private static bool IsVectorIndex(CollectionIndex index) => index.IndexType == 1 && index.Name != "_id";

        /// <summary>
        /// Keep the vector section only when it names exactly this page's vector indexes. A release
        /// without vector support (5.0.21) that rewrote the index list of a file a vector prerelease
        /// wrote left the old bytes after the new list: they may not even decode. Without their
        /// section, the vector indexes have no metadata, which a writable open reports as damage
        /// (a rebuild then drops only them) instead of every open failing.
        /// </summary>
        private void ReadVectorSection(BufferReader r)
        {
            var section = new Dictionary<string, VectorIndexMetadata>(StringComparer.Ordinal);
            var vectorIndexes = _indexes.Values.Where(IsVectorIndex).ToArray();
            try
            {
                var count = r.ReadByte();
                for (var i = 0; i < count; i++)
                {
                    var name = r.ReadCString();
                    if (section.ContainsKey(name))
                    {
                        this.MarkDamagedVectorSection(vectorIndexes, $"lists '{name}' more than once");
                        return;
                    }
                    section.Add(name, new VectorIndexMetadata(r));
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                this.MarkDamagedVectorSection(vectorIndexes, "cannot be decoded");
                return;
            }

            var missing = vectorIndexes.Where(x => !section.ContainsKey(x.Name)).Select(x => $"'{x.Name}'").ToArray();
            var undeclared = section.Keys.Where(x => !vectorIndexes.Any(i => i.Name == x)).Select(x => $"'{x}'").ToArray();
            if (missing.Length > 0 || undeclared.Length > 0)
            {
                var faults = new List<string>();
                if (missing.Length > 0) faults.Add("has no entry for " + string.Join(", ", missing));
                if (undeclared.Length > 0) faults.Add("lists undeclared " + string.Join(", ", undeclared));
                this.MarkDamagedVectorSection(vectorIndexes, string.Join(" and ", faults));
                return;
            }

            // The section decoded completely and names exactly these indexes, so each entry can be
            // checked on its own: keep every entry that passes for recovery (a rebuild recreates it),
            // while the recorded damage still refuses vector queries and writes on this collection.
            var damaged = new List<(string Name, string Fault)>();
            foreach (var index in vectorIndexes)
            {
                var metadata = section[index.Name];
                var fault =
                    metadata.Slot != index.Slot ? $"stores slot {metadata.Slot} for index slot {index.Slot}" :
                    metadata.Dimensions == 0 ? "stores 0 dimensions" :
                    !Enum.IsDefined(typeof(VectorDistanceMetric), metadata.Metric) ? $"stores undefined metric {(byte)metadata.Metric}" :
                    null;

                if (fault == null) this.SetVectorIndexMetadata(index.Name, metadata);
                else damaged.Add((index.Name, fault));
            }

            if (damaged.Count > 0)
            {
                _damagedVectorIndexes = damaged.Select(x => x.Name).ToArray();
                _vectorMetadataFault = $"collection page {this.PageID}: " +
                    string.Join("; ", damaged.Select(x => $"the entry of '{x.Name}' {x.Fault}"));
            }
        }

        // The section as a whole is unusable, so none of the vector indexes has metadata; the
        // diagnostic names the cause, not an arbitrary index.
        private void MarkDamagedVectorSection(CollectionIndex[] vectorIndexes, string fault)
        {
            _damagedVectorIndexes = vectorIndexes.Select(x => x.Name).ToArray();
            _vectorMetadataFault = $"the vector section on collection page {this.PageID} {fault}";
        }

        internal bool HasDamagedVectorMetadata => _vectorMetadataFault != null;

        internal string VectorMetadataFault => _vectorMetadataFault;

        internal void ThrowIfDamagedVectorMetadata(string collectionName)
        {
            if (!this.HasDamagedVectorMetadata) return;

            var names = string.Join(", ", _damagedVectorIndexes.Select(x => $"'{x}'"));
            var subject = _damagedVectorIndexes.Length == 1
                ? $"Vector index {names} in collection '{collectionName}' has"
                : $"Vector indexes {names} in collection '{collectionName}' have";

            throw LiteException.InvalidVectorMetadata(
                $"{subject} no usable metadata ({_vectorMetadataFault}). " +
                "Rebuild the database before querying or writing.");
        }
    }
}
