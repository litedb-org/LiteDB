using System;
using System.Collections.Generic;
using System.Linq;

namespace LiteDB.Engine
{
    /// <summary>
    /// What is needed to repair the _id index of one collection: how often it has a key, and the documents on the data
    /// pages of the collection that no _id index names. Nothing is read until something is damaged.
    /// </summary>
    internal sealed class RecoveryV7
    {
        private readonly string _collection;
        private readonly PageReaderV7 _reader;
        private readonly IndexMapV7 _indexes;
        private readonly DataReaderV7 _data;
        private readonly ContentReaderV7 _contents;
        private readonly Func<IEnumerable<IndexNodeV7>> _readEntries;

        private Dictionary<BsonValue, int> _keys;
        private readonly List<DataBlockV7> _repeated = new List<DataBlockV7>();
        private Dictionary<BsonValue, DataBlockV7> _unnamed;

        public RecoveryV7(string collection, PageReaderV7 reader, IndexMapV7 indexes, DataReaderV7 data, ContentReaderV7 contents, Func<IEnumerable<IndexNodeV7>> readEntries)
        {
            _collection = collection;
            _reader = reader;
            _indexes = indexes;
            _data = data;
            _contents = contents;
            _readEntries = readEntries;
        }

        /// <summary>
        /// Number of _id index entries with this key
        /// </summary>
        public int CountEntries(BsonValue id)
        {
            if (_keys == null)
            {
                _keys = new Dictionary<BsonValue, int>(IdComparerV7.Instance);

                foreach (var node in _readEntries())
                {
                    var key = node.ReadKey();

                    if (key is null) continue;

                    _keys.TryGetValue(key, out var count);
                    _keys[key] = count + 1;
                }
            }

            return _keys.TryGetValue(id, out var result) ? result : 0;
        }

        /// <summary>
        /// Find a document that no entry leads to, although its data page belongs to the collection. Returns null if
        /// there is none, or if the key has several entries, so that one of them is damaged.
        /// </summary>
        public DataBlockV7 FindUnnamed(BsonValue key)
        {
            if (key is null || this.CountEntries(key) > 1) return null;

            this.LoadUnnamed();

            return _unnamed.TryGetValue(key, out var block) ? block : null;
        }

        /// <summary>
        /// All documents that no entry leads to, on pages that certainly belong to the collection. v4 never puts
        /// documents of two collections into one page.
        /// </summary>
        public IEnumerable<DataBlockV7> GetUnnamed()
        {
            this.LoadUnnamed();

            return _unnamed.Values.Where(x => x != null).Concat(_repeated).Where(x => _indexes.GetOwner(_collection, x.Position.PageID, true) == DataOwnerV7.Same);
        }

        /// <summary>
        /// Find the documents of entries with a wrong link in blocks that only the entry of another document leads to: its number is
        /// damaged, or the block is an older one. The same rules apply as for a document that no entry leads to.
        /// </summary>
        public List<KeyValuePair<LossV7, DataBlockV7>> FindMisnamed(CollectionStateV7 state)
        {
            var missing = new Dictionary<BsonValue, LossV7>(IdComparerV7.Instance);
            var found = new Dictionary<LossV7, DataBlockV7>();

            foreach (var loss in state.Losses.Where(x => x.Primary && x.IsFound == false))
            {
                // if several entries have the key, one of them is damaged
                if (loss.Node.ReadKey() is BsonValue key && this.CountEntries(key) == 1) missing[key] = loss;
            }

            if (missing.Count == 0) return found.ToList();

            foreach (var page in this.GetPages())
            {
                // the only entry that leads to the page is a wrong one, so the page can be that of a lost collection
                if (_indexes.HasAllCollections == false && _indexes.GetOwner(_collection, page.PageID, true) != DataOwnerV7.Same) continue;

                foreach (var block in page.Blocks.Where(x => state.Returned.Contains(x.Place) == false && state.LatePlaces.Contains(x.Place) == false && _indexes.IsContested(x.Position) == false))
                {
                    if (_data.IsShared(block, false)) continue;

                    var content = this.Read(block);

                    if (content.Error != null || content.Id is null || content.Bytes.IsDoubtful) continue;
                    if (missing.TryGetValue(content.Id, out var loss) == false) continue;

                    // the block was refused for another reason
                    if (loss.Node.DataBlock.Equals(block.Position)) continue;

                    // two documents with the same _id: nothing tells which one is right
                    found[loss] = found.ContainsKey(loss) ? null : block;
                }
            }

            return found.Where(x => x.Value != null).ToList();
        }

        /// <summary>
        /// Data pages that an entry names, and that certainly belong to the collection
        /// </summary>
        private IEnumerable<PageV7> GetPages()
        {
            var pages = new HashSet<uint>(_readEntries().Select(x => x.DataBlock.PageID));

            foreach (var pageID in pages.OrderBy(x => x))
            {
                var owner = _indexes.GetOwner(_collection, pageID, true);

                if (owner != DataOwnerV7.Same && owner != DataOwnerV7.Likely) continue;

                var page = _reader.ReadPage(pageID, PageV7.TYPE_DATA, out _);

                if (page != null && page.IsMisnamed == false) yield return page;
            }
        }

        /// <summary>
        /// Read a document once, however often it is asked for
        /// </summary>
        private ContentV7 Read(DataBlockV7 block)
        {
            var content = _contents.GetKnown(block) ?? _contents.Read(block, null);

            _contents.Remember(block, content);

            return content;
        }

        private void LoadUnnamed()
        {
            if (_unnamed != null) return;

            _unnamed = new Dictionary<BsonValue, DataBlockV7>(IdComparerV7.Instance);

            foreach (var page in this.GetPages())
            {
                var repeated = new HashSet<ushort>(page.Blocks.GroupBy(x => x.Position.Index).Where(x => x.Count() > 1).Select(x => x.Key));

                foreach (var block in page.Blocks)
                {
                    // of two blocks with the same index, an entry can mean only one
                    if (_indexes.IsReferenced(block.Position) && repeated.Contains(block.Position.Index) == false) continue;
                    if (_data.IsShared(block, false)) continue;

                    var content = this.Read(block);

                    if (content.Error != null || content.Id is null || content.Bytes.IsDoubtful) continue;

                    if (_unnamed.TryGetValue(content.Id, out var other) == false)
                    {
                        _unnamed[content.Id] = block;
                        continue;
                    }

                    // two documents with the same _id: nothing tells which one is right
                    if (other != null) _repeated.Add(other);
                    _repeated.Add(block);
                    _unnamed[content.Id] = null;
                }
            }
        }
    }
}
