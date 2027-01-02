using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.Engine;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// Independent oracle: the compact codec as it was before it read pages in place and encoded into
    /// a rented buffer (commit ed0799232). Files written by it exist, so its bytes and its refusals are
    /// the contract. Never change it to follow the production codec.
    /// </summary>
    internal static class CompactCodecOracle
    {
        /// <summary>Payload, null when the document must stay BSON, or the exception that kept it BSON.</summary>
        internal static byte[] Encode(BsonDocument document, Catalog catalog, Func<ulong, bool> admit, out List<StorageSchema> pending)
        {
            using (var writer = new Writer(catalog, admit))
            {
                pending = writer.Pending;
                return writer.Encode(document);
            }
        }

        /// <summary>Decode a stored payload including its header; throws for every damaged one.</summary>
        internal static BsonDocument Decode(byte[] stored, SchemaCatalog catalog, bool utcDate, HashSet<string> fields = null)
        {
            using (var header = new BufferReader(stored))
            {
                if (header.ReadInt32() != CompactDocumentWriter.Magic || header.ReadByte() != 1 || header.ReadByte() != 0)
                    throw new InvalidDataException("Invalid compact magic/version/flags.");
                var length = header.ReadInt32();
                if (length < 16 || length > Constants.MAX_DOCUMENT_SIZE) throw new InvalidDataException("Invalid compact document length.");
                using (var reader = new Reader(header.ReadBytes(length - 10), () => catalog, utcDate)) return reader.Decode(fields);
            }
        }

        internal sealed class Catalog
        {
            private readonly HashSet<ulong> _candidates = new HashSet<ulong>();
            internal List<StorageSchema> Schemas { get; } = new List<StorageSchema>();

            internal StorageSchema Select(string[] fields, List<StorageSchema> pending, Func<ulong, bool> admit = null)
            {
                if (fields.Length == 0 || fields.Length > StorageSchema.MaxFields) return null;
                foreach (var schema in Schemas) if (Matches(schema, fields)) return schema;
                foreach (var schema in pending) if (Matches(schema, fields)) return schema;
                if (Schemas.Count + pending.Count >= StorageSchema.MaxSchemas) return null;
                // Admission is a hint only. Hash collisions can admit a shape earlier,
                // but persisted schemas and references always use the complete verified definition.
                var hash = 14695981039346656037UL;
                foreach (var field in fields)
                {
                    hash = unchecked((hash ^ (uint)field.Length) * 1099511628211UL);
                    foreach (var character in field) hash = unchecked((hash ^ character) * 1099511628211UL);
                }
                var repeated = admit != null ? admit(hash) : _candidates.Contains(hash);
                if (!repeated)
                {
                    if (_candidates.Count >= StorageSchema.MaxSchemas) _candidates.Clear();
                    if (admit == null) _candidates.Add(hash);
                    return null;
                }
                if (fields.Any(f => StorageSchema.Utf8.GetByteCount(f) > StorageSchema.MaxNameBytes || f.IndexOf('\0') >= 0)) return null;
                var candidate = new StorageSchema((uint)(Schemas.Count + pending.Count + 1), fields);
                if (candidate.Definition.Length + 12 > 4096) return null;
                pending.Add(candidate);
                return candidate;
            }

            private static bool Matches(StorageSchema schema, string[] fields)
            {
                var next = 0;
                foreach (var field in schema.Fields)
                {
                    if (next < fields.Length && field == fields[next]) next++;
                }
                return next == fields.Length;
            }
        }

        internal sealed class Reader : IDisposable
        {
            private readonly MemoryStream _stream;
            private readonly BinaryReader _reader;
            private readonly Func<SchemaCatalog> _catalog;
            private readonly bool _utcDate;
            internal uint SchemaId { get; private set; }

            internal Reader(byte[] payload, Func<SchemaCatalog> catalog, bool utcDate)
            {
                _stream = new MemoryStream(payload, false);
                _reader = new BinaryReader(_stream, StorageSchema.Utf8);
                _catalog = catalog;
                _utcDate = utcDate;
            }

            internal BsonDocument Decode(HashSet<string> fields)
            {
                var result = ReadDocument(0);
                if (_stream.Position != _stream.Length) throw new InvalidDataException("Trailing compact bytes.");
                if (fields != null && fields.Count > 0)
                {
                    var selected = new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);
                    var filtered = new BsonDocument();
                    foreach (var element in result.GetElements()) if (selected.Contains(element.Key)) filtered.Add(element.Key, element.Value);
                    return filtered;
                }
                return result;
            }

            private int Bound(int count, int minimumBytes = 1)
            {
                if (count < 0 || count > (_stream.Length - _stream.Position) / minimumBytes)
                    throw new InvalidDataException("Compact length/count exceeds payload.");
                return count;
            }

            private byte[] Bytes(int count)
            {
                Bound(count);
                var bytes = _reader.ReadBytes(count);
                if (bytes.Length != count) throw new EndOfStreamException();
                return bytes;
            }

            private string Name()
            {
                var name = StorageSchema.Utf8.GetString(Bytes(_reader.ReadUInt16()));
                if (name.IndexOf('\0') >= 0) throw new InvalidDataException("Invalid compact field name.");
                return name;
            }

            private BsonDocument ReadDocument(int depth)
            {
                if (depth > 64) throw new InvalidDataException("Compact nesting limit.");
                var result = new BsonDocument();
                var id = _reader.ReadUInt32();
                if (id == 0)
                {
                    var count = Bound(_reader.ReadUInt16(), 3);
                    for (var i = 0; i < count; i++) Add(result, Name(), ReadValue(depth + 1));
                }
                else
                {
                    SchemaId = id;
                    var schema = _catalog().Get(id, _reader.ReadUInt64());
                    var bitmap = Bytes((schema.Fields.Length + 7) / 8);
                    var unused = schema.Fields.Length % 8;
                    if (unused != 0 && (bitmap[bitmap.Length - 1] >> unused) != 0) throw new InvalidDataException("Invalid presence bitmap.");
                    for (var i = 0; i < schema.Fields.Length; i++)
                    {
                        if ((bitmap[i / 8] & (1 << (i % 8))) != 0) Add(result, schema.Fields[i], ReadValue(depth + 1));
                    }
                }
                return result;
            }

            private static void Add(BsonDocument document, string name, BsonValue value)
            {
                if (document.ContainsKey(name)) throw new InvalidDataException("Duplicate compact field.");
                document.Add(name, value);
            }

            private BsonValue ReadValue(int depth)
            {
                if (depth > 64) throw new InvalidDataException("Compact nesting limit.");
                var type = (BsonType)_reader.ReadByte();
                switch (type)
                {
                    case BsonType.Document: return ReadDocument(depth);
                    case BsonType.Array:
                        var count = Bound(_reader.ReadInt32());
                        var array = new BsonArray();
                        for (var i = 0; i < count; i++) array.Add(ReadValue(depth + 1));
                        return array;
                    case BsonType.Int32: return _reader.ReadInt32();
                    case BsonType.Int64: return _reader.ReadInt64();
                    case BsonType.Double: return _reader.ReadDouble();
                    case BsonType.Decimal: return new decimal(new[] { _reader.ReadInt32(), _reader.ReadInt32(), _reader.ReadInt32(), _reader.ReadInt32() });
                    case BsonType.String: return StorageSchema.Utf8.GetString(Bytes(_reader.ReadInt32()));
                    case BsonType.Binary: return Bytes(_reader.ReadInt32());
                    case BsonType.Guid: return new Guid(Bytes(16));
                    case BsonType.ObjectId: return new ObjectId(Bytes(12));
                    case BsonType.Boolean:
                        var boolean = _reader.ReadByte();
                        if (boolean > 1) throw new InvalidDataException("Invalid compact boolean.");
                        return boolean == 1;
                    case BsonType.DateTime:
                        var ms = _reader.ReadInt64();
                        if (ms >= 253402300800000) return DateTime.MaxValue;
                        if (ms <= -62135596800000) return DateTime.MinValue;
                        var date = BsonValue.UnixEpoch.AddMilliseconds(ms);
                        return _utcDate ? date : date.ToLocalTime();
                    case BsonType.Vector:
                        var dimensions = Bound(_reader.ReadUInt16(), 4);
                        var vector = new float[dimensions];
                        for (var i = 0; i < dimensions; i++) vector[i] = _reader.ReadSingle();
                        return new BsonVector(vector);
                    case BsonType.Null: return BsonValue.Null;
                    case BsonType.MinValue: return BsonValue.MinValue;
                    case BsonType.MaxValue: return BsonValue.MaxValue;
                    default: throw new InvalidDataException("Unknown compact value type.");
                }
            }

            public void Dispose() => _reader.Dispose();
        }

        internal sealed class Writer : IDisposable
        {
            internal const int Magic = unchecked((int)0xC14C4442);
            private readonly MemoryStream _stream = new MemoryStream();
            private readonly BinaryWriter _writer;
            private readonly Catalog _catalog;
            private readonly Func<ulong, bool> _admit;
            internal List<StorageSchema> Pending { get; } = new List<StorageSchema>();

            internal Writer(Catalog catalog, Func<ulong, bool> admit = null)
            {
                _catalog = catalog;
                _admit = admit;
                _writer = new BinaryWriter(_stream, StorageSchema.Utf8, true);
            }

            internal byte[] Encode(BsonDocument document)
            {
                _writer.Write(Magic);
                _writer.Write((byte)1);
                _writer.Write((byte)0);
                _writer.Write(0); // exact total length filled once, after all schema choices
                if (!WriteDocument(document, 0)) return null;
                if (_stream.Length > Constants.MAX_DOCUMENT_SIZE) return null;
                var length = (int)_stream.Length;
                _stream.Position = 6;
                _writer.Write(length);
                return _stream.ToArray();
            }

            private void WriteName(string name)
            {
                var bytes = StorageSchema.Utf8.GetBytes(name);
                if (bytes.Length > ushort.MaxValue || name.IndexOf('\0') >= 0) throw new NotSupportedException("Compact field name limit.");
                _writer.Write((ushort)bytes.Length);
                _writer.Write(bytes);
            }

            private bool WriteDocument(BsonDocument document, int depth)
            {
                if (depth > 64) throw new NotSupportedException("Compact nesting limit.");
                var elements = document.GetElements().ToArray();
                if (elements.Length > ushort.MaxValue) throw new NotSupportedException("Compact field count limit.");
                var fields = elements.Select(e => e.Key).ToArray();
                var schema = _catalog.Select(fields, Pending, _admit);
                // Dynamic scalar dictionaries cannot save space without a reused shape.
                // Avoid encoding/copying every value merely to reject the result later.
                if (_admit != null && depth == 0 && schema == null && !elements.Any(e => e.Value.IsArray || e.Value.IsDocument)) return false;
                _writer.Write(schema?.Id ?? 0);
                if (schema == null)
                {
                    _writer.Write((ushort)elements.Length);
                    foreach (var element in elements)
                    {
                        WriteName(element.Key);
                        WriteValue(element.Value, depth + 1);
                    }
                }
                else
                {
                    _writer.Write(schema.Fingerprint);
                    var bitmap = new byte[(schema.Fields.Length + 7) / 8];
                    var next = 0;
                    for (var slot = 0; slot < schema.Fields.Length; slot++)
                    {
                        if (next < fields.Length && schema.Fields[slot] == fields[next])
                        {
                            bitmap[slot / 8] |= (byte)(1 << (slot % 8));
                            next++;
                        }
                    }
                    _writer.Write(bitmap);
                    foreach (var element in elements) WriteValue(element.Value, depth + 1);
                }
                return true;
            }

            private void WriteValue(BsonValue value, int depth)
            {
                if (depth > 64) throw new NotSupportedException("Compact nesting limit.");
                _writer.Write((byte)value.Type);
                switch (value.Type)
                {
                    case BsonType.Document: WriteDocument(value.AsDocument, depth); break;
                    case BsonType.Array:
                        _writer.Write(value.AsArray.Count);
                        foreach (var item in value.AsArray) WriteValue(item, depth + 1);
                        break;
                    case BsonType.Int32: _writer.Write(value.AsInt32); break;
                    case BsonType.Int64: _writer.Write(value.AsInt64); break;
                    case BsonType.Double: _writer.Write(value.AsDouble); break;
                    case BsonType.Decimal:
                        foreach (var part in decimal.GetBits(value.AsDecimal)) _writer.Write(part);
                        break;
                    case BsonType.String:
                        var text = StorageSchema.Utf8.GetBytes(value.AsString);
                        _writer.Write(text.Length);
                        _writer.Write(text);
                        break;
                    case BsonType.Binary:
                        _writer.Write(value.AsBinary.Length);
                        _writer.Write(value.AsBinary);
                        break;
                    case BsonType.Guid: _writer.Write(value.AsGuid.ToByteArray()); break;
                    case BsonType.ObjectId: _writer.Write(value.AsObjectId.ToByteArray()); break;
                    case BsonType.Boolean: _writer.Write(value.AsBoolean); break;
                    case BsonType.DateTime:
                        var date = value.AsDateTime;
                        var utc = date == DateTime.MinValue || date == DateTime.MaxValue ? date : date.ToUniversalTime();
                        _writer.Write(Convert.ToInt64((utc - BsonValue.UnixEpoch).TotalMilliseconds));
                        break;
                    case BsonType.Vector:
                        Constants.ENSURE(value.AsVector.Length <= ushort.MaxValue, "Vector length must fit into UInt16");
                        _writer.Write((ushort)value.AsVector.Length);
                        foreach (var item in value.AsVector) _writer.Write(item);
                        break;
                    case BsonType.Null:
                    case BsonType.MinValue:
                    case BsonType.MaxValue: break;
                    default: throw new NotSupportedException("Unsupported compact value.");
                }
            }

            public void Dispose()
            {
                _writer.Dispose();
                _stream.Dispose();
            }
        }
    }
}
