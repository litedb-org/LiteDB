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
        private Dictionary<string, CollectionIndex> _indexes;
        private Dictionary<string, VectorIndexMetadata> _vectorIndexes = NoVectorIndexes;

        // Every transaction parses its collection pages, and few have vector indexes. Never changed:
        // SetVectorIndexMetadata gives a page its own dictionary first.
        private static readonly Dictionary<string, VectorIndexMetadata> NoVectorIndexes = new Dictionary<string, VectorIndexMetadata>();

        public CollectionPage(PageBuffer buffer, uint pageID)
            : base(buffer, pageID, PageType.Collection)
        {
            _indexes = new Dictionary<string, CollectionIndex>();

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

            try
            {
                this.ReadIndexes();
            }
            catch (Exception ex) when (StorageDamage.IsDecodeFailure(ex))
            {
                throw StorageDamage.Report(ex, $"index list on collection page {this.PageID}");
            }
        }

        private void ReadIndexes()
        {
            // create new buffer area to store BsonDocument indexes
            var area = _buffer.Slice(PAGE_HEADER_SIZE, PAGE_SIZE - PAGE_HEADER_SIZE);

            using (var r = new BufferReader(area, false))
            {
                // read position for FreeDataPage and FreeIndexPage
                for(var i = 0; i < PAGE_FREE_LIST_SLOTS; i++)
                {
                    this.FreeDataPageList[i] = r.ReadUInt32();
                }

                // skip reserved area
                r.Skip(P_INDEXES - PAGE_HEADER_SIZE - r.Position);

                var count = r.ReadByte(); // 1 byte

                _indexes = new Dictionary<string, CollectionIndex>(count);

                for(var i = 0; i < count; i++)
                {
                    var index = new CollectionIndex(r);

                    _indexes[index.Name] = index;
                }

                // Released v5 engines wrote only ordinary indexes (IndexType 0) and never cleared the
                // bytes after the index list, so a dropped index leaves a stale tail there. Every
                // writer of a vector index (IndexType 1) stores its section right after the list.
                if (this.HasVectorIndexEntry()) this.ReadVectorSection(r);
            }
        }

        private bool HasVectorIndexEntry()
        {
            foreach (var index in _indexes.Values)
            {
                if (IsVectorIndex(index)) return true;
            }

            return false;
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
        public CollectionIndex PK
        {
            get
            {
                // Every release creates it with this expression
                if (_indexes.TryGetValue("_id", out var index) && index.Unique && index.IndexType == 0 && index.Expression == "$._id") return index;

                throw LiteException.InvalidDatafileState($"collection page {this.PageID} has no primary key index");
            }
        }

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
        /// Get all indexes in this collection page. The concrete type gives foreach a struct enumerator.
        /// </summary>
        public Dictionary<string, CollectionIndex>.ValueCollection GetCollectionIndexes()
        {
            return _indexes.Values;
        }

        /// <summary>
        /// Get all collections array based on slot number
        /// </summary>
        public CollectionIndex[] GetCollectionIndexesSlots()
        {
            ENSURE(_indexes.Count > 0, "collection page {0} has no index", this.PageID);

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

        /// <summary>
        /// Get all vector indexes. Every written document asks, so a collection without any costs no iterator.
        /// </summary>
        public IEnumerable<(CollectionIndex Index, VectorIndexMetadata Metadata)> GetVectorIndexes()
        {
            return _vectorIndexes.Count == 0 ?
                Array.Empty<(CollectionIndex Index, VectorIndexMetadata Metadata)>() :
                this.EnumerateVectorIndexes();
        }

        private IEnumerable<(CollectionIndex Index, VectorIndexMetadata Metadata)> EnumerateVectorIndexes()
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
        /// The 5.x releases counted on after slot 255 and gave slot 0 of the primary key to a second index.
        /// </summary>
        internal byte GetFreeSlot()
        {
            if (_indexes.Count == 0) return 0;

            var last = _indexes.Max(x => x.Value.Slot);

            if (last < byte.MaxValue) return (byte)(last + 1);

            var used = new HashSet<byte>(_indexes.Values.Select(x => x.Slot));

            return (byte)Enumerable.Range(0, byte.MaxValue).First(x => !used.Contains((byte)x));
        }

        /// <summary>The indexes that have the slot of the primary key too.</summary>
        internal CollectionIndex[] GetIndexesInPrimarySlot() => _indexes.TryGetValue("_id", out var primary) ?
            _indexes.Values.Where(x => x.Slot == primary.Slot && x != primary).ToArray() :
            Array.Empty<CollectionIndex>();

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

            if (_indexes.Count == 255 || totalLength > P_INDEXES_COUNT) throw new LiteException(0, $"This collection has no more space for new indexes");

            var slot = this.GetFreeSlot();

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

            if (_indexes.Count == 255 || totalLength > P_INDEXES_COUNT) throw new LiteException(0, $"This collection has no more space for new indexes");

            var slot = this.GetFreeSlot();

            var index = new CollectionIndex(slot, 1, name, expr, false);
            var metadata = new VectorIndexMetadata(slot, dimensions, metric);

            _indexes[name] = index;
            this.SetVectorIndexMetadata(name, metadata);

            this.IsDirty = true;

            return (index, metadata);
        }

        private void SetVectorIndexMetadata(string name, VectorIndexMetadata metadata)
        {
            if (ReferenceEquals(_vectorIndexes, NoVectorIndexes)) _vectorIndexes = new Dictionary<string, VectorIndexMetadata>();
            _vectorIndexes[name] = metadata;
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
            if (_vectorIndexes.Count > 0) _vectorIndexes.Remove(name);

            this.IsDirty = true;
        }

    }
}
