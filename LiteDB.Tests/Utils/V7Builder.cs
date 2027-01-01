using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LiteDB.Tests
{
    /// <summary>
    /// Writes small v7 datafiles for cases that the released 4.1.4 corpus does not have. Each collection has one
    /// index with one level, and its own data pages, as in v4.
    /// </summary>
    internal sealed class V7Builder
    {
        internal sealed class Entry
        {
            public BsonValue Key;
            public byte[] Document;
            public long DateTicks; // key of a date as v3 writes it, with parts of a millisecond

            // filled by Build
            public uint Page;
            public ushort Index;
            public int BlockOffset;
            public uint Extend = V7Image.None;
            public uint NodePage;
            public int LinkOffset; // offset of the data block address in the index page
            public string Address => Page + ":" + Index;
        }

        private const int HeaderSize = 25;
        private const int ExtendSize = V7Image.PageSize - HeaderSize;

        private readonly List<KeyValuePair<string, List<Entry>>> _collections = new List<KeyValuePair<string, List<Entry>>>();
        private readonly List<byte[]> _pages = new List<byte[]>();

        /// <summary>Expression of a second index without entries, as "name=expression"</summary>
        public string SecondIndex = "";

        /// <summary>Entries that a refused insert left behind: no links and no document</summary>
        public BsonValue Leftover;

        /// <summary>Entries of an index are next to each other in the order of the keys. Otherwise, neighbours are on different pages, as if
        /// the documents were inserted in another order.</summary>
        public bool IsOrdered = true;

        public List<Entry> Add(string collection, params BsonDocument[] docs) =>
            this.Add(collection, docs.Select(x => new Entry { Key = x["_id"], Document = BsonSerializer.Serialize(x) }).ToArray());

        public List<Entry> Add(string collection, params Entry[] entries)
        {
            _collections.Add(new KeyValuePair<string, List<Entry>>(collection, entries.ToList()));
            return _collections.Last().Value;
        }

        public byte[] this[uint page] => _pages[(int)page];
        public byte[] ToArray()
        {
            var result = new byte[_pages.Count * V7Image.PageSize];
            for (var i = 0; i < _pages.Count; i++) Buffer.BlockCopy(_pages[i], 0, result, i * V7Image.PageSize, V7Image.PageSize);
            return result;
        }
        public uint CollectionPage(int ordinal) => (uint)ordinal + 2;
        public void Set(uint page, int offset, uint value) => BitConverter.GetBytes(value).CopyTo(this[page], offset);
        public void Set(uint page, int offset, ushort value) => BitConverter.GetBytes(value).CopyTo(this[page], offset);

        /// <summary>Let the index entry of one document lead to another one</summary>
        public void Relink(Entry entry, Entry target)
        {
            this.Set(entry.NodePage, entry.LinkOffset, target.Page);
            this.Set(entry.NodePage, entry.LinkOffset + 4, target.Index);
        }

        public V7Builder Build(int headerEntries = int.MaxValue)
        {
            for (var i = 0; i < 2 + _collections.Count; i++) this.NewPage(0);
            Array.Clear(_pages[1], 0, V7Image.PageSize); // v4 never writes the page of its file locks

            for (var i = 0; i < _collections.Count; i++)
            {
                var entries = _collections[i].Value;
                foreach (var entry in entries.Where(x => x.Document.Length + 8 > ExtendSize)) this.WriteExtend(entry);
                this.WriteBlocks(entries);
                var nodes = this.WriteNodes(entries);
                this.WriteCollection(i, nodes.First(), nodes.Last());
            }

            this.WritePage(0, 1, 0, w =>
            {
                w.Write(Encoding.ASCII.GetBytes("** This is a LiteDB file **"));
                w.Write((byte)7);
                w.Write((ushort)0);
                w.Write(V7Image.None);
                w.Write((uint)_pages.Count - 1);
                w.Write((ushort)0);
                w.Write(new byte[36]);
                var count = Math.Min(_collections.Count, headerEntries);
                w.Write((byte)count);
                for (var i = 0; i < count; i++)
                {
                    WriteText(w, _collections[i].Key);
                    w.Write(this.CollectionPage(i));
                }
            });
            return this;
        }

        private uint NewPage(byte type)
        {
            _pages.Add(new byte[V7Image.PageSize]);
            this.WritePage((uint)_pages.Count - 1, type, 0, w => { });
            return (uint)_pages.Count - 1;
        }

        private void WritePage(uint page, byte type, int count, Action<BinaryWriter> content)
        {
            using (var writer = new BinaryWriter(new MemoryStream(this[page])))
            {
                writer.Write(page);
                writer.Write(type);
                writer.Write(V7Image.None);
                writer.Write(V7Image.None);
                writer.Write((ushort)count);
                writer.BaseStream.Position = HeaderSize;
                content(writer);
            }
        }

        private void WriteExtend(Entry entry)
        {
            var previous = V7Image.None;
            for (var i = 0; i < entry.Document.Length; i += ExtendSize)
            {
                var page = this.NewPage(5);
                var length = Math.Min(ExtendSize, entry.Document.Length - i);
                Buffer.BlockCopy(entry.Document, i, this[page], HeaderSize, length);
                this.Set(page, V7Image.ItemCount, (ushort)length);
                this.Set(page, V7Image.PrevPage, previous);
                if (previous == V7Image.None) entry.Extend = page; else this.Set(previous, V7Image.NextPage, page);
                previous = page;
            }
        }

        private void WriteBlocks(List<Entry> entries)
        {
            uint page = 0;
            var offset = V7Image.PageSize;
            ushort index = 0;
            foreach (var entry in entries)
            {
                var data = entry.Extend == V7Image.None ? entry.Document : new byte[0];
                if (offset + 8 + data.Length > V7Image.PageSize)
                {
                    page = this.NewPage(4);
                    offset = HeaderSize;
                    index = 0;
                }
                entry.Page = page;
                entry.Index = index;
                entry.BlockOffset = offset;
                this.Set(page, offset, index);
                this.Set(page, offset + 2, entry.Extend);
                this.Set(page, offset + 6, (ushort)data.Length);
                data.CopyTo(this[page], offset + 8);
                this.Set(page, V7Image.ItemCount, ++index);
                offset += 8 + data.Length;
            }
        }

        private List<(uint, ushort)> WriteNodes(List<Entry> entries)
        {
            var keys = new[] { BsonValue.MinValue }.Concat(entries.Select(x => x.Key)).Concat(new[] { BsonValue.MaxValue }).ToList();
            uint page = 0;
            var offset = V7Image.PageSize;
            ushort index = 0;

            if (Leftover is object) keys.Add(Leftover);

            var links = new int[keys.Count];
            var result = new (uint, ushort)[keys.Count];
            // the first and the last entry come first in v4 as well
            var order = Enumerable.Range(0, keys.Count).OrderBy(x => IsOrdered || x == 0 || x > entries.Count ? 0 : x * 37 % 101 + 1);

            foreach (var i in order)
            {
                var ticks = i > 0 && i <= entries.Count ? entries[i - 1].DateTicks : 0;
                var key = ticks != 0 ? BitConverter.GetBytes(ticks) : GetKey(keys[i]);
                if (offset + 16 + 2 + 1 + key.Length + 18 > V7Image.PageSize)
                {
                    page = this.NewPage(3);
                    offset = HeaderSize;
                    index = 0;
                }
                var link = offset + 16 + 2 + 1 + key.Length;
                this.Set(page, offset, index);
                this[page][offset + 2] = 1;
                this.Set(page, offset + 16, (ushort)key.Length);
                this[page][offset + 18] = (byte)keys[i].Type;
                key.CopyTo(this[page], offset + 19);
                for (var n = 0; n < 3; n++) this.SetAddress(page, link + n * 6, (V7Image.None, ushort.MaxValue));
                if (i > 0 && i <= entries.Count)
                {
                    var entry = entries[i - 1];
                    entry.NodePage = page;
                    entry.LinkOffset = link;
                    this.SetAddress(page, link, (entry.Page, entry.Index));
                }
                result[i] = (page, index);
                links[i] = link;
                this.Set(page, V7Image.ItemCount, ++index);
                offset = link + 18;
            }
            for (var i = 1; i <= entries.Count + 1; i++)
            {
                this.SetAddress(result[i].Item1, links[i] + 6, result[i - 1]);
                this.SetAddress(result[i - 1].Item1, links[i - 1] + 12, result[i]);
            }
            return result.Take(entries.Count + 2).ToList();
        }

        private void SetAddress(uint page, int offset, (uint, ushort) address)
        {
            this.Set(page, offset, address.Item1);
            this.Set(page, offset + 4, address.Item2);
        }

        private void WriteCollection(int ordinal, (uint, ushort) head, (uint, ushort) tail) => this.WritePage(this.CollectionPage(ordinal), 2, 1, w =>
        {
            WriteText(w, _collections[ordinal].Key);
            w.Write((long)_collections[ordinal].Value.Count);
            w.Write(V7Image.None);
            for (var slot = 0; slot < 16; slot++)
            {
                WriteText(w, slot == 0 ? "_id" : slot == 1 ? SecondIndex : "");
                w.Write(slot == 0);
                foreach (var address in new[] { head, tail })
                {
                    w.Write(slot == 0 ? address.Item1 : V7Image.None);
                    w.Write(slot == 0 ? address.Item2 : ushort.MaxValue);
                }
                w.Write(V7Image.None);
            }
        });

        private static void WriteText(BinaryWriter writer, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static byte[] GetKey(BsonValue key)
        {
            switch (key.Type)
            {
                case BsonType.MinValue: case BsonType.MaxValue: return new byte[0];
                case BsonType.Int32: return BitConverter.GetBytes(key.AsInt32);
                case BsonType.Double: return BitConverter.GetBytes(key.AsDouble);
                case BsonType.Document: return BsonSerializer.Serialize(key.AsDocument);
                case BsonType.String: return Encoding.UTF8.GetBytes(key.AsString);
                case BsonType.DateTime: return BitConverter.GetBytes(key.AsDateTime.ToUniversalTime().Ticks);
                default: throw new NotSupportedException(key.Type.ToString());
            }
        }
    }
}
