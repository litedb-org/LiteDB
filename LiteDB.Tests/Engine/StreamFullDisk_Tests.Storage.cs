using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;

namespace LiteDB.Tests.Engine
{
    public partial class StreamFullDisk_Tests
    {
        private static string[] Reopened(Stream stream, LimitedStream storage, string password)
        {
            using var copy = new LimitedStream(storage.ToArray());
            string[] fromCopy, again;
            using (var db = Open(copy, password)) fromCopy = Dump(db);
            storage.Space = long.MaxValue;
            using (var db = Open(stream, password))
            {
                again = Dump(db);
                db.GetCollection("later").Insert(new BsonDocument { ["_id"] = 1, ["pad"] = new string('z', 30000) });
            }
            stream.Flush();
            using (var last = new LimitedStream(storage.ToArray()))
            using (var db = Open(last, password))
            {
                db.GetCollection("later").Count().Should().Be(1);
                db.DropCollection("later").Should().BeTrue();
                Dump(db).Should().Equal(again);
            }
            fromCopy.Should().Equal(again);
            return again;
        }

        /// <summary>As new LiteDatabase(stream) opens it, which takes no password.</summary>
        private static LiteDatabase Open(Stream stream, string password, bool eachCommit = true) => password == null
            ? new LiteDatabase(stream)
            : new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, Password = password, CheckpointEachCommit = eachCommit }));

        private static byte[] Create(string password)
        {
            using var stream = new LimitedStream(Array.Empty<byte>());
            using (var db = Open(stream, password))
            {
                db.GetCollection("rows").EnsureIndex("name", "LOWER($.name)");
                db.GetCollection("rows").Insert(Enumerable.Range(1, 50).Select(Row));
            }
            return stream.ToArray();
        }

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["name"] = "Name " + id % 9, ["pad"] = new string('x', id % 2 == 1 ? 10 : 20000 + id) };

        private static string[] Expected(int saved) => Rows(Enumerable.Range(1, 50).Concat(Enumerable.Range(1001, saved)));

        private static string[] Rows(IEnumerable<int> ids) => Rows(ids.Select(Row));

        private static string[] Rows(IEnumerable<BsonDocument> rows)
        {
            using var db = new LiteDatabase(new MemoryStream());
            db.GetCollection("rows").EnsureIndex("name", "LOWER($.name)");
            db.GetCollection("rows").Insert(rows);
            return Dump(db);
        }

        /// <summary>Every document, and for every index the documents that a walk over it finds, in key order.</summary>
        private static string[] Dump(LiteDatabase db)
        {
            var lines = new List<string>();
            foreach (var name in db.GetCollectionNames().OrderBy(x => x, StringComparer.Ordinal))
            {
                var collection = db.GetCollection(name);
                lines.AddRange(collection.FindAll().ToArray().Select(x => name + ":" + JsonSerializer.Serialize(x)).OrderBy(x => x, StringComparer.Ordinal));
                foreach (var index in db.GetCollection("$indexes").Find(Query.EQ("collection", name)).ToArray().OrderBy(x => x["name"].AsString, StringComparer.Ordinal))
                {
                    var ids = collection.Find(Query.All(index["name"].AsString)).Select(x => x["_id"].ToString()).ToArray();
                    lines.Add(name + "/" + index["name"].AsString + "/" + index["expression"].AsString + "/" + index["unique"] + ":" +
                        string.Join(",", ids.OrderBy(x => x, StringComparer.Ordinal)));
                }
            }
            return lines.ToArray();
        }

        private static Stream Buffered(LimitedStream storage, int size) => size == 0 ? storage : (Stream)new BufferedStream(storage, size);

        private sealed class LimitedTempStream : TempStream
        {
            internal long Space = long.MaxValue;

            public override void Write(byte[] buffer, int offset, int count)
            {
                var fits = (int)Math.Max(0, Math.Min(count, Space - this.Position));
                base.Write(buffer, offset, fits);
                if (fits < count) throw new IOException("No space left on device");
            }
        }

        /// <summary>
        /// A file on a disk with room for a number of bytes, in blocks as a file system takes them: a new length
        /// takes none. A write that does not fit writes what fits and fails; with Late it is only refused by the
        /// sync, and only by one to the device, as on some network file systems.
        /// </summary>
        private sealed class LimitedStream : Stream, IDurableStream
        {
            private readonly MemoryStream _bytes = new MemoryStream();
            private readonly HashSet<long> _blocks = new HashSet<long>();
            private readonly int _block;
            internal long Space = long.MaxValue;
            internal bool Late;
            internal bool CannotShrink;

            internal LimitedStream(byte[] bytes, int block = Step)
            {
                _block = block;
                this.Write(bytes, 0, bytes.Length);
                _bytes.Position = 0;
            }

            internal LimitedStream(LimitedStream other) : this(other.ToArray(), other._block)
            {
                _blocks.IntersectWith(other._blocks);
            }

            internal void LeaveOutZeros()
            {
                var bytes = this.ToArray();
                _blocks.RemoveWhere(x => bytes.Skip((int)x * _block).Take(_block).All(value => value == 0));
            }

            internal long Used => (long)_blocks.Count * _block;
            internal byte[] ToArray() => _bytes.ToArray();
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => true;
            public override long Length => _bytes.Length;
            public override long Position { get => _bytes.Position; set => _bytes.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _bytes.Read(buffer, offset, count);
            public override long Seek(long offset, SeekOrigin origin) => _bytes.Seek(offset, origin);

            public void FlushToDisk()
            {
                if (this.Used > Space) throw new IOException("No space left on device");
            }

            public override void SetLength(long value)
            {
                if (CannotShrink) throw new NotSupportedException();
                _bytes.SetLength(value);
                _blocks.RemoveWhere(x => x * _block >= value);
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                while (count > 0)
                {
                    var block = _bytes.Position / _block;
                    if (!_blocks.Contains(block))
                    {
                        if (!Late && this.Used + _block > Space) throw new IOException("No space left on device");
                        _blocks.Add(block);
                    }
                    var part = (int)Math.Min(count, (block + 1) * _block - _bytes.Position);
                    _bytes.Write(buffer, offset, part);
                    offset += part;
                    count -= part;
                }
            }

            // BufferedStream disposes its stream; the test still reads what reached the disk.
            protected override void Dispose(bool disposing) { }
        }
    }
}
