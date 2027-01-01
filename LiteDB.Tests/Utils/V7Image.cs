using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace LiteDB.Tests
{
    /// <summary>
    /// A datafile written by LiteDB 4.1.4 (the documents of <see cref="Corpus"/>) that a test can damage.
    /// Finds structures by their documented offsets, independent of the reader under test.
    /// </summary>
    internal sealed class V7Image
    {
        public const int PageSize = 4096;
        public const int PrevPage = 5;
        public const int NextPage = 9;
        public const int ItemCount = 13;
        public const uint None = uint.MaxValue;

        internal sealed class Node
        {
            public uint Page;
            public int Offset;
            public int Index;
            public int Levels;
            public int DataBlockOffset;
            public uint BlockPage;
            public ushort BlockIndex;
            public int PrevOffset(int level = 0) => DataBlockOffset + 6 + level * 12;
            public int NextOffset(int level = 0) => PrevOffset(level) + 6;
        }

        internal sealed class Block
        {
            public uint Page;
            public ushort Index;
            public int ExtendOffset;
            public uint Extend;
            public int DataOffset;
            public int DataLength;
            public string Address => Page + ":" + Index;
        }

        internal sealed class Index
        {
            public int NameOffset;
            public int UniqueOffset;
            public string Name;
            public uint HeadPage;
            public int HeadIndex;
            public uint TailPage;
            public int HeadOffset => UniqueOffset + 1;
            public int TailOffset => HeadOffset + 6;
        }

        private readonly AesEncryption _aes;
        private readonly byte[][] _pages;

        public string Password { get; }
        public int PageCount => _pages.Length;

        public V7Image(bool encrypted)
        {
            this.Password = encrypted ? Corpus.Password : null;

            var pages = encrypted ? _encryptedPages.Value : _plainPages.Value;

            if (encrypted) _aes = new AesEncryption(this.Password, GetSalt(pages[0]));

            _pages = pages.Select(x => (byte[])x.Clone()).ToArray();
        }

        // the decrypted fixtures: tests build hundreds of images
        private static readonly Lazy<byte[][]> _plainPages = new Lazy<byte[][]>(() => ReadPages(null));
        private static readonly Lazy<byte[][]> _encryptedPages = new Lazy<byte[][]>(() => ReadPages(Corpus.Password));

        private static byte[] GetSalt(byte[] header) => header.Skip(25 + 27 + 1 + 12 + 20).Take(16).ToArray();

        private static byte[][] ReadPages(string password)
        {
            byte[] bytes;

            using (var zip = ZipFile.OpenRead(ArtifactFixtures.Path("litedb-4.1.4-" + (password != null ? "encrypted" : "plain") + ".zip")))
            using (var source = zip.Entries.Single().Open())
            using (var target = new MemoryStream())
            {
                source.CopyTo(target);
                bytes = target.ToArray();
            }

            var pages = new byte[bytes.Length / PageSize][];

            for (var i = 0; i < pages.Length; i++)
            {
                pages[i] = new byte[PageSize];
                Buffer.BlockCopy(bytes, i * PageSize, pages[i], 0, PageSize);
            }

            if (password == null) return pages;

            using (var aes = new AesEncryption(password, GetSalt(pages[0])))
            {
                for (var i = 1; i < pages.Length; i++) pages[i] = aes.Decrypt(pages[i]);
            }

            return pages;
        }

        /// <summary>Decrypted content of a page. Changes are part of the image.</summary>
        public byte[] this[uint page] => _pages[page];

        public byte Type(uint page) => _pages[page][4];
        public uint UInt32(uint page, int offset) => BitConverter.ToUInt32(_pages[page], offset);
        public ushort UInt16(uint page, int offset) => BitConverter.ToUInt16(_pages[page], offset);
        public void Set(uint page, int offset, uint value) => BitConverter.GetBytes(value).CopyTo(_pages[page], offset);
        public void Set(uint page, int offset, ushort value) => BitConverter.GetBytes(value).CopyTo(_pages[page], offset);

        public byte[] ToArray(params byte[][] journal)
        {
            var result = new byte[(_pages.Length + journal.Length) * PageSize];

            for (var i = 0; i < _pages.Length; i++)
            {
                Buffer.BlockCopy(i == 0 || _aes == null ? _pages[i] : _aes.Encrypt(_pages[i]), 0, result, i * PageSize, PageSize);
            }

            for (var i = 0; i < journal.Length; i++) journal[i].CopyTo(result, (_pages.Length + i) * PageSize);

            return result;
        }

        /// <summary>Header entry of a collection: offset of its page id</summary>
        public int HeaderEntry(string collection)
        {
            var offset = 25 + 27 + 1 + 12 + 20 + 16;
            for (var count = _pages[0][offset++]; count > 0; count--)
            {
                var length = BitConverter.ToInt32(_pages[0], offset);
                var name = Encoding.UTF8.GetString(_pages[0], offset + 4, length);
                offset += 4 + length;
                if (name == collection) return offset;
                offset += 4;
            }
            throw new InvalidOperationException("No collection " + collection);
        }

        public uint CollectionPage(string collection) => this.UInt32(0, this.HeaderEntry(collection));

        public List<Index> Indexes(string collection)
        {
            var page = this.CollectionPage(collection);
            var offset = 25 + 4 + (int)this.UInt32(page, 25) + 8 + 4;
            var result = new List<Index>();
            for (var slot = 0; slot < 16; slot++)
            {
                var length = (int)this.UInt32(page, offset);
                var unique = offset + 4 + length;
                if (length > 0)
                {
                    result.Add(new Index
                    {
                        NameOffset = offset + 4,
                        UniqueOffset = unique,
                        Name = Encoding.UTF8.GetString(_pages[page], offset + 4, length),
                        HeadPage = this.UInt32(page, unique + 1),
                        HeadIndex = this.UInt16(page, unique + 5),
                        TailPage = this.UInt32(page, unique + 7)
                    });
                }
                offset = unique + 1 + 6 + 6 + 4;
            }
            return result;
        }

        public List<Node> Nodes(uint page)
        {
            var result = new List<Node>();
            var offset = 25;
            for (var i = this.UInt16(page, ItemCount); i > 0; i--)
            {
                var node = new Node { Page = page, Offset = offset, Index = this.UInt16(page, offset), Levels = _pages[page][offset + 2] };
                node.DataBlockOffset = offset + 16 + 2 + 1 + this.UInt16(page, offset + 16);
                node.BlockPage = this.UInt32(page, node.DataBlockOffset);
                node.BlockIndex = this.UInt16(page, node.DataBlockOffset + 4);
                result.Add(node);
                offset = node.PrevOffset(node.Levels);
            }
            return result;
        }

        public List<Block> Blocks(uint page)
        {
            var result = new List<Block>();
            var offset = 25;
            for (var i = this.UInt16(page, ItemCount); i > 0; i--)
            {
                var block = new Block { Page = page, Index = this.UInt16(page, offset), ExtendOffset = offset + 2, DataOffset = offset + 8 };
                block.Extend = this.UInt32(page, block.ExtendOffset);
                block.DataLength = this.UInt16(page, offset + 6);
                result.Add(block);
                offset = block.DataOffset + block.DataLength;
            }
            return result;
        }

        /// <summary>Entries of an index in key order, without its first and last entry</summary>
        public List<Node> Chain(Index index)
        {
            var result = new List<Node>();
            var node = this.Nodes(index.HeadPage).Single(x => x.Index == index.HeadIndex);
            while (true)
            {
                var page = this.UInt32(node.Page, node.NextOffset());
                var slot = this.UInt16(node.Page, node.NextOffset() + 4);
                if (page == None) return result.Take(result.Count - 1).ToList();
                node = this.Nodes(page).Single(x => x.Index == slot);
                result.Add(node);
            }
        }

        public Block BlockOf(Node node) => this.Blocks(node.BlockPage).Single(x => x.Index == node.BlockIndex);

        public List<uint> ExtendChain(Block block)
        {
            var result = new List<uint>();
            for (var page = block.Extend; page != None; page = this.UInt32(page, NextPage)) result.Add(page);
            return result;
        }

        /// <summary>Data block of each document. The number of a document is in its bytes, behind the name "sequence".</summary>
        public Dictionary<int, Block> Documents(string collection) => this.Chain(this.Indexes(collection)[0])
            .Select(this.BlockOf).ToDictionary(this.Sequence);

        private int Sequence(Block block)
        {
            var page = block.Extend == None ? _pages[block.Page] : _pages[block.Extend];
            var name = Encoding.ASCII.GetBytes("\u0010sequence\0");
            for (var i = block.Extend == None ? block.DataOffset : 25; ; i++)
            {
                if (name.Select((x, n) => page[i + n] == x).All(x => x)) return BitConverter.ToInt32(page, i + name.Length);
            }
        }
    }
}
