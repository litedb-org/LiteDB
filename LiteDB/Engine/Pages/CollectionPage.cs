using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using LiteDB.Vector;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class CollectionPage : BasePage
    {
        #region Buffer Field Positions

        public const int P_INDEXES = 96; // 96-8192 (64 + 32 header = 96)
        public const int P_INDEXES_COUNT = PAGE_SIZE - P_INDEXES; // 8096

        #endregion

        /// <summary>
        /// Free data page linked-list (N lists for different range of FreeBlocks)
        /// </summary>
        public uint[] FreeDataPageList { get; } = new uint[PAGE_FREE_LIST_SLOTS];

        /// <summary>
        /// All indexes references for this collection
        /// </summary>
        private readonly Dictionary<string, CollectionIndex> _indexes = new Dictionary<string, CollectionIndex>();
        private readonly Dictionary<string, VectorIndexMetadata> _vectorIndexes = new Dictionary<string, VectorIndexMetadata>();
        private string _damagedVectorMetadataIndex;

        public CollectionPage(PageBuffer buffer, uint pageID)
            : base(buffer, pageID, PageType.Collection)
        {
            for(var i = 0; i < PAGE_FREE_LIST_SLOTS; i++)
            {
                this.FreeDataPageList[i] = uint.MaxValue;
            }
        }

        public CollectionPage(PageBuffer buffer)
            : base(buffer)
        {
            if (this.PageType != PageType.Collection)
            {
                ENSURE(false, "page type must be collection page, but it is {0}", this.PageType);
            }

            if (this.PageType != PageType.Collection) throw LiteException.InvalidPageType(PageType.Collection, this);

            this.ReadStorageMetadata();

            // create new buffer area to store BsonDocument indexes
            var area = _buffer.Slice(PAGE_HEADER_SIZE, PAGE_SIZE - PAGE_HEADER_SIZE);

            using (var r = new BufferReader(new[] { area }, false))
            {
                // read position for FreeDataPage and FreeIndexPage
                for(var i = 0; i < PAGE_FREE_LIST_SLOTS; i++)
                {
                    this.FreeDataPageList[i] = r.ReadUInt32();
                }

                // skip reserved area
                r.Skip(P_INDEXES - PAGE_HEADER_SIZE - r.Position);

                var count = r.ReadByte(); // 1 byte

                for(var i = 0; i < count; i++)
                {
                    var index = new CollectionIndex(r);

                    _indexes[index.Name] = index;
                }

                // Released v5 engines wrote only ordinary indexes (IndexType 0) and never cleared the
                // bytes after the index list, so a dropped index leaves a stale tail there. Every
                // writer of a vector index (IndexType 1) stores its section right after the list.
                if (_indexes.Values.Any(x => x.IndexType == 1)) this.ReadVectorSection(r);
            }
        }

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
            var vectorIndexes = _indexes.Values.Where(x => x.IndexType == 1).ToArray();
            try
            {
                var count = r.ReadByte();
                for (var i = 0; i < count; i++)
                {
                    var name = r.ReadCString();
                    if (section.ContainsKey(name))
                    {
                        this.MarkDamagedVectorMetadata(vectorIndexes);
                        return;
                    }
                    section.Add(name, new VectorIndexMetadata(r));
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                this.MarkDamagedVectorMetadata(vectorIndexes);
                return;
            }

            var names = vectorIndexes.Select(x => x.Name);
            if (!section.Keys.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(names.OrderBy(x => x, StringComparer.Ordinal)))
            {
                this.MarkDamagedVectorMetadata(vectorIndexes.FirstOrDefault(x => !section.ContainsKey(x.Name)) ?? vectorIndexes[0]);
                return;
            }

            // The section decoded completely and names exactly these indexes, so each entry can be
            // checked on its own: keep every entry that passes for recovery (a rebuild recreates it),
            // while the recorded damage still refuses vector queries and writes on this collection.
            foreach (var index in vectorIndexes)
            {
                var metadata = section[index.Name];
                if (metadata.Slot != index.Slot || metadata.Dimensions == 0 ||
                    !Enum.IsDefined(typeof(VectorDistanceMetric), metadata.Metric))
                {
                    if (_damagedVectorMetadataIndex == null) this.MarkDamagedVectorMetadata(index);
                    continue;
                }

                _vectorIndexes[index.Name] = metadata;
            }
        }

        private void MarkDamagedVectorMetadata(IEnumerable<CollectionIndex> indexes)
        {
            _damagedVectorMetadataIndex = indexes.FirstOrDefault()?.Name ?? "unknown";
        }

        private void MarkDamagedVectorMetadata(CollectionIndex index)
        {
            _damagedVectorMetadataIndex = index?.Name ?? "unknown";
        }

        internal bool HasDamagedVectorMetadata => _damagedVectorMetadataIndex != null;

        internal void ThrowIfDamagedVectorMetadata(string collectionName)
        {
            if (!this.HasDamagedVectorMetadata) return;

            throw LiteException.InvalidVectorMetadata(
                $"Vector index '{_damagedVectorMetadataIndex}' in collection '{collectionName}' has no usable metadata. " +
                "Rebuild the database before querying or writing.");
        }

        public override PageBuffer UpdateBuffer()
        {
            this.EnsurePageOwnership();

            // if page was deleted, do not write in content area (must keep with 0 only)
            if (this.PageType == PageType.Empty) return base.UpdateBuffer();

            var area = _buffer.Slice(PAGE_HEADER_SIZE, PAGE_SIZE - PAGE_HEADER_SIZE);

            using (var w = new BufferWriter(area))
            {
                // read position for FreeDataPage and FreeIndexPage
                for (var i = 0; i < PAGE_FREE_LIST_SLOTS; i++)
                {
                    w.Write(this.FreeDataPageList[i]);
                }

                // skip reserved area (indexes starts at position 96)
                w.Skip(P_INDEXES - PAGE_HEADER_SIZE - w.Position);

                w.Write((byte)_indexes.Count); // 1 byte

                foreach (var index in _indexes.Values)
                {
                    index.UpdateBuffer(w);
                }

                w.Write((byte)_vectorIndexes.Count);

                foreach (var pair in _vectorIndexes)
                {
                    w.WriteCString(pair.Key);
                    pair.Value.UpdateBuffer(w);
                }
            }

            return base.UpdateBuffer();
        }

        /// <summary>
        /// Get PK index
        /// </summary>
        public CollectionIndex PK { get { return _indexes["_id"]; } }

        /// <summary>
        /// Get index from index name (index name is case sensitive) - returns null if not found
        /// </summary>
        public CollectionIndex GetCollectionIndex(string name)
        {
            if (_indexes.TryGetValue(name, out var index))
            {
                return index;
            }

            return null;
        }

        /// <summary>
        /// Get all indexes in this collection page
        /// </summary>
        public ICollection<CollectionIndex> GetCollectionIndexes()
        {
            return _indexes.Values;
        }

        /// <summary>
        /// Get all collections array based on slot number
        /// </summary>
        public CollectionIndex[] GetCollectionIndexesSlots()
        {
            var indexes = new CollectionIndex[_indexes.Max(x => x.Value.Slot) + 1];

            foreach (var index in _indexes.Values)
            {
                indexes[index.Slot] = index;
            }

            return indexes;
        }

        private int GetSerializedLength(int additionalIndexLength, int additionalVectorLength)
        {
            var length = 1 + _indexes.Sum(x => CollectionIndex.GetLength(x.Value)) + additionalIndexLength;

            length += 1 + _vectorIndexes.Sum(x => GetVectorMetadataLength(x.Key)) + additionalVectorLength;

            return length;
        }

        private static int GetVectorMetadataLength(string name)
        {
            return StringEncoding.UTF8.GetByteCount(name) + 1 + VectorIndexMetadata.GetLength();
        }

        public IEnumerable<(CollectionIndex Index, VectorIndexMetadata Metadata)> GetVectorIndexes()
        {
            foreach (var pair in _vectorIndexes)
            {
                if (_indexes.TryGetValue(pair.Key, out var index))
                {
                    yield return (index, pair.Value);
                }
            }
        }

        public VectorIndexMetadata GetVectorIndexMetadata(string name)
        {
            return _vectorIndexes.TryGetValue(name, out var metadata) ? metadata : null;
        }

        /// <summary>
        /// Insert new index inside this collection page
        /// </summary>
        public CollectionIndex InsertCollectionIndex(string name, string expr, bool unique)
        {
            if (_indexes.ContainsKey(name) || _vectorIndexes.ContainsKey(name))
            {
                throw LiteException.IndexAlreadyExist(name);
            }

            var totalLength = this.GetSerializedLength(CollectionIndex.GetLength(name, expr), 0);

            if (_indexes.Count == 255 || totalLength >= P_INDEXES_COUNT) throw new LiteException(0, $"This collection has no more space for new indexes");

            var slot = (byte)(_indexes.Count == 0 ? 0 : (_indexes.Max(x => x.Value.Slot) + 1));

            var index = new CollectionIndex(slot, 0, name, expr, unique);

            _indexes[name] = index;

            this.IsDirty = true;

            return index;
        }

        public (CollectionIndex Index, VectorIndexMetadata Metadata) InsertVectorIndex(string name, string expr, ushort dimensions, VectorDistanceMetric metric)
        {
            if (_indexes.ContainsKey(name) || _vectorIndexes.ContainsKey(name))
            {
                throw LiteException.IndexAlreadyExist(name);
            }

            var totalLength = this.GetSerializedLength(CollectionIndex.GetLength(name, expr), GetVectorMetadataLength(name));

            if (_indexes.Count == 255 || totalLength >= P_INDEXES_COUNT) throw new LiteException(0, $"This collection has no more space for new indexes");

            var slot = (byte)(_indexes.Count == 0 ? 0 : (_indexes.Max(x => x.Value.Slot) + 1));

            var index = new CollectionIndex(slot, 1, name, expr, false);
            var metadata = new VectorIndexMetadata(slot, dimensions, metric);

            _indexes[name] = index;
            _vectorIndexes[name] = metadata;

            this.IsDirty = true;

            return (index, metadata);
        }

        /// <summary>
        /// Return index instance and mark as updatable
        /// </summary>
        public CollectionIndex UpdateCollectionIndex(string name)
        {
            this.IsDirty = true;

            return _indexes[name];
        }

        /// <summary>
        /// Remove index reference in this page
        /// </summary>
        public void DeleteCollectionIndex(string name)
        {
            _indexes.Remove(name);
            _vectorIndexes.Remove(name);

            this.IsDirty = true;
        }

    }
}
