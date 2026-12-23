using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;

namespace LiteDB.Tests.Engine
{
    /// <summary>A payload stored in data blocks of a chosen size, whose bytes can be damaged in place.</summary>
    internal sealed class StoredPayload : IDisposable
    {
        private readonly LiteEngine _engine;
        private readonly Snapshot _snapshot;
        private readonly List<BufferSlice> _blocks = new List<BufferSlice>();
        private readonly BorrowedDocumentReader _borrowed;
        private readonly BufferReader _owning;
        private readonly BorrowedFieldPath[] _paths;
        private readonly DataService _data;
        internal PageAddress Address { get; } = PageAddress.Empty;
        internal SchemaCatalog Schemas => _snapshot.Schemas;

        internal StoredPayload(byte[] payload, IEnumerable<StorageSchema> schemas, int blockSize, bool utcDate, params string[] paths)
        {
            _engine = new LiteEngine(new EngineSettings { DataStream = new MemoryStream(), LogStream = new MemoryStream() });
            _engine.Insert("docs", new[] { new BsonDocument { ["_id"] = 1 } }, BsonAutoId.Int32);
            _engine.BeginTrans().Should().BeTrue();
            _snapshot = _engine.GetMonitor().GetThreadTransaction().CreateSnapshot(LockMode.Write, "docs", false);
            _snapshot.Schemas.Count.Should().Be(0, "a write loads the catalog before it adds to it");
            _snapshot.CommitSchemas(schemas.ToList());
            DataBlock last = null;
            for (var offset = 0; offset < payload.Length; offset += blockSize)
            {
                var count = Math.Min(blockSize, payload.Length - offset);
                var page = _snapshot.GetFreeDataPage(count + DataBlock.DATA_BLOCK_FIXED_SIZE);
                var block = page.InsertBlock(count, last != null);
                _snapshot.AddOrRemoveFreeDataList(page);
                if (last == null) Address = block.Position;
                else last.SetNextBlock(block.Position);
                _blocks.Add(block.Buffer);
                last = block;
            }
            _data = new DataService(_snapshot, uint.MaxValue);
            Store(payload);
            _paths = paths.Select((path, slot) =>
            {
                BorrowedFieldPath.TryCreate(path.Split('.'), slot, out var result).Should().BeTrue();
                return result;
            }).ToArray();
            _borrowed = new BorrowedDocumentReader(_paths, utcDate, _data);
            _owning = new BufferReader(_data, utcDate);
            UtcDate = utcDate;
        }

        private bool UtcDate { get; }

        internal void Store(byte[] payload)
        {
            var offset = 0;
            foreach (var block in _blocks)
            {
                Buffer.BlockCopy(payload, offset, block.Array, block.Offset, block.Count);
                offset += block.Count;
            }
            offset.Should().Be(payload.Length);
        }

        internal BsonDocument Decode(HashSet<string> fields)
        {
            try
            {
                _owning.Reset(Address);
                return _data.ReadDocument(_owning, fields, UtcDate, Address).GetValue();
            }
            finally { _owning.Dispose(); }
        }

        /// <summary>Read the fields of a generated entity into <paramref name="values"/>, which can be reused.</summary>
        internal void ReadMapped(MappedValues values)
        {
            try
            {
                _owning.Reset(Address);
                values.Clear();
                _data.ReadMapped(_owning, values, UtcDate, Address);
            }
            finally { _owning.Dispose(); }
        }

        /// <summary>Run a consumer on the reused owning reader.</summary>
        internal void Read<TConsumer>(ref TConsumer consumer) where TConsumer : struct, ICompactDocumentConsumer
        {
            try
            {
                _owning.Reset(Address);
                _owning.Compact.Read(_owning.ReadInt32(), _data.ReadSchemas, UtcDate, _data.CollectionName, Address, ref consumer);
            }
            finally { _owning.Dispose(); }
        }

        /// <summary>Open the first block without reading the document: what <see cref="Read"/> does besides the cursor.</summary>
        internal void OpenOnly()
        {
            try
            {
                _owning.Reset(Address);
                _owning.ReadInt32();
            }
            finally { _owning.Dispose(); }
        }

        /// <summary>One value per path; containers and other undecoded values keep only their type.</summary>
        internal (BsonType Type, BsonValue Value)[] Borrow()
        {
            using var values = new BorrowedValueBuffer(_paths.Length);
            values.Reset(_paths.Length);
            try
            {
                _borrowed.Read(Address, values).Should().BeTrue("compact documents never need the owning fallback");
                return _paths.Select((_, i) => (values[i].Type, values[i].TryMaterialize(out var value) ? value : null)).ToArray();
            }
            finally { _borrowed.Dispose(); }
        }

        public void Dispose()
        {
            _engine.Rollback();
            _engine.Dispose();
        }
    }

    /// <summary>Writes payloads the encoder never would.</summary>
    internal sealed class PayloadBuilder
    {
        private readonly List<byte> _bytes = new List<byte>();

        /// <summary>An inline document: _id, a field with the given payload, then Wanted = 2.</summary>
        internal static byte[] Document(Action<PayloadBuilder> skipped, string skippedName = "Skipped", byte fields = 3)
        {
            var builder = new PayloadBuilder().Int32(CompactDocumentWriter.Magic).Bytes(1, 0).Int32(0).Int32(0).Bytes(fields, 0)
                .Name("_id").Type(BsonType.Int32).Int32(1).Name(skippedName);
            skipped(builder);
            var bytes = builder.Name("Wanted").Type(BsonType.Int32).Int32(2)._bytes.ToArray();
            BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 6);
            return bytes;
        }

        /// <summary>
        /// Nested inline documents that each claim 65,535 fields. Every claim fits in the remaining bytes,
        /// so the damage is found only at the deepest level.
        /// </summary>
        internal static byte[] FieldClaims(int depth)
        {
            var builder = new PayloadBuilder().Int32(CompactDocumentWriter.Magic).Bytes(1, 0).Int32(0);
            for (var i = 0; i < depth; i++) builder.Int32(0).Bytes(0xFF, 0xFF).Name("a").Type(BsonType.Document);
            var bytes = builder.Bytes(new byte[200_000])._bytes.ToArray();
            BitConverter.GetBytes(bytes.Length).CopyTo(bytes, 6);
            return bytes;
        }

        internal PayloadBuilder Bytes(params byte[] values) { _bytes.AddRange(values); return this; }
        internal PayloadBuilder Type(BsonType type) => Bytes((byte)type);
        internal PayloadBuilder Int32(int value) => Bytes(BitConverter.GetBytes(value));

        internal PayloadBuilder Name(string name)
        {
            var bytes = StorageSchema.Utf8.GetBytes(name);
            return Bytes((byte)bytes.Length, (byte)(bytes.Length >> 8)).Bytes(bytes);
        }
    }
}
