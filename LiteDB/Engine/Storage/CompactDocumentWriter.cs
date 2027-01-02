using System;
using System.Buffers;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>Encode one document into one rented buffer.</summary>
    internal sealed class CompactDocumentWriter : IDisposable
    {
        internal const int Magic = unchecked((int)0xC14C4442);
        private readonly SchemaCatalog _catalog;
        private readonly Func<ulong, bool> _admit;
        private CompactDocumentBuffer _buffer;
        internal List<StorageSchema> Pending { get; } = new List<StorageSchema>();

        internal CompactDocumentWriter(SchemaCatalog catalog, Func<ulong, bool> admit = null, int capacity = 512)
        {
            _catalog = catalog;
            _admit = admit;
            _buffer = new CompactDocumentBuffer(capacity);
        }

        /// <summary>Encode into an exact, caller-owned array; null when the document must stay BSON.</summary>
        internal byte[] Encode(BsonDocument document) => TryEncode(document, out _) ? _buffer.ToArray() : null;

        /// <summary>
        /// Encode into the rented buffer; false when the document must stay BSON. Limits found inside the recursion are
        /// returned, not thrown: it runs up to 64 levels deep on whatever stack the caller left.
        /// </summary>
        internal bool TryEncode(BsonDocument document, out int length)
        {
            length = 0;
            _buffer.Reset();
            _buffer.Write(Magic);
            _buffer.Write((byte)1);
            _buffer.Write((byte)0);
            _buffer.Write(0); // exact total length filled once, after all schema choices
            if (!WriteDocument(document, 0)) return false;
            if (_buffer.Length > Constants.MAX_DOCUMENT_SIZE) return false;
            length = _buffer.Length;
            _buffer.Overwrite(6, length);
            return true;
        }

        /// <summary>Move ownership of the rented buffer to the caller.</summary>
        internal CompactDocumentBuffer DetachBuffer()
        {
            var buffer = _buffer;
            _buffer = null;
            return buffer;
        }

        private bool WriteName(string name)
        {
            var bytes = StorageSchema.Utf8.GetByteCount(name);
            if (bytes > ushort.MaxValue || name.IndexOf('\0') >= 0) return false;
            _buffer.Write((ushort)bytes);
            _buffer.Write(name, bytes);
            return true;
        }

        private bool WriteDocument(BsonDocument document, int depth)
        {
            if (depth > CompactDocumentReader.MaxDepth || !NestingGuard.HasStack()) return false;
            var elements = ArrayPool<KeyValuePair<string, BsonValue>>.Shared.Rent(document.Count);
            try { return WriteElements(elements, CopyElements(document, elements), depth); }
            finally { ArrayPool<KeyValuePair<string, BsonValue>>.Shared.Return(elements, true); }
        }

        // The order of BsonDocument.GetElements, which the stored bytes depend on.
        internal static int CopyElements(BsonDocument document, KeyValuePair<string, BsonValue>[] elements)
        {
            var values = (Dictionary<string, BsonValue>)document.RawValue;
            var count = 0;
            if (values.TryGetValue("_id", out var id)) elements[count++] = new KeyValuePair<string, BsonValue>("_id", id);
            foreach (var element in values)
            {
                if (!element.Key.Equals("_id", StringComparison.OrdinalIgnoreCase)) elements[count++] = element;
            }
            return count;
        }

        private bool WriteElements(KeyValuePair<string, BsonValue>[] elements, int count, int depth)
        {
            if (count > ushort.MaxValue) return false;
            var schema = _catalog.Select(elements, count, Pending, _admit);
            // Dynamic scalar dictionaries cannot save space without a reused shape.
            // Avoid encoding/copying every value merely to reject the result later.
            if (_admit != null && depth == 0 && schema == null && !HasContainer(elements, count)) return false;
            _buffer.Write(schema?.Id ?? 0u);
            if (schema == null)
            {
                _buffer.Write((ushort)count);
                for (var i = 0; i < count; i++)
                {
                    if (!WriteName(elements[i].Key) || !WriteValue(elements[i].Value, depth + 1)) return false;
                }
                return true;
            }
            _buffer.Write(schema.Fingerprint);
            WriteBitmap(schema, elements, count);
            for (var i = 0; i < count; i++)
            {
                if (!WriteValue(elements[i].Value, depth + 1)) return false;
            }
            return true;
        }

        private void WriteBitmap(StorageSchema schema, KeyValuePair<string, BsonValue>[] elements, int count)
        {
            var bitmap = _buffer.Reserve((schema.Fields.Length + 7) / 8);
            bitmap.Clear();
            var next = 0;
            for (var slot = 0; slot < schema.Fields.Length && next < count; slot++)
            {
                if (schema.Fields[slot] != elements[next].Key) continue;
                bitmap[slot / 8] |= (byte)(1 << (slot % 8));
                next++;
            }
        }

        private static bool HasContainer(KeyValuePair<string, BsonValue>[] elements, int count)
        {
            for (var i = 0; i < count; i++)
                if (elements[i].Value.IsArray || elements[i].Value.IsDocument) return true;
            return false;
        }

        private bool WriteValue(BsonValue value, int depth)
        {
            if (depth > CompactDocumentReader.MaxDepth) return false;
            _buffer.Write((byte)value.Type);
            switch (value.Type)
            {
                case BsonType.Document: return WriteDocument(value.AsDocument, depth);
                case BsonType.Array:
                    if (!NestingGuard.HasStack()) return false;
                    var array = value.AsArray;
                    _buffer.Write(array.Count);
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (!WriteValue(array[i], depth + 1)) return false;
                    }
                    break;
                case BsonType.Int32: _buffer.Write(value.AsInt32); break;
                case BsonType.Int64: _buffer.Write(value.AsInt64); break;
                case BsonType.Double: _buffer.Write(value.AsDouble); break;
                case BsonType.Decimal: WriteDecimal(value.AsDecimal); break;
                case BsonType.String:
                    var text = value.AsString;
                    var bytes = StorageSchema.Utf8.GetByteCount(text);
                    _buffer.Write(bytes);
                    _buffer.Write(text, bytes);
                    break;
                case BsonType.Binary:
                    _buffer.Write(value.AsBinary.Length);
                    _buffer.Write(value.AsBinary);
                    break;
                case BsonType.Guid: WriteGuid(value.AsGuid); break;
                case BsonType.ObjectId: value.AsObjectId.WriteBytes(_buffer.Reserve(12)); break;
                case BsonType.Boolean: _buffer.Write(value.AsBoolean ? (byte)1 : (byte)0); break;
                case BsonType.DateTime:
                    _buffer.Write(Convert.ToInt64((value.StoredUtc - BsonValue.UnixEpoch).TotalMilliseconds));
                    break;
                case BsonType.Vector:
                    DocumentWriteCheck.RequireVectorLength(value.AsVector);
                    _buffer.Write((ushort)value.AsVector.Length);
                    _buffer.Write(value.AsVector);
                    break;
                case BsonType.Null:
                case BsonType.MinValue:
                case BsonType.MaxValue: break;
                default: return false;
            }
            return true;
        }

        private void WriteDecimal(decimal value)
        {
#if NETCOREAPP
            Span<int> parts = stackalloc int[4];
            decimal.GetBits(value, parts);
#else
            var parts = decimal.GetBits(value);
#endif
            foreach (var part in parts) _buffer.Write(part);
        }

        private void WriteGuid(Guid value)
        {
#if NETCOREAPP
            value.TryWriteBytes(_buffer.Reserve(16));
#else
            _buffer.Write(value.ToByteArray());
#endif
        }

        public void Dispose()
        {
            _buffer?.Dispose();
            _buffer = null;
        }
    }
}
