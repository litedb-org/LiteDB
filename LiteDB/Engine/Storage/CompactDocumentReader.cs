using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace LiteDB.Engine
{
    /// <summary>Reads the root document of an open payload. A struct, so that reading allocates nothing for it.</summary>
    internal interface ICompactDocumentConsumer
    {
        void Read(CompactDocumentReader cursor);
    }

    /// <summary>A consumer broke the cursor protocol. This is a bug in LiteDB, never damage in the file.</summary>
    internal sealed class CompactCursorMisuseException : Exception
    {
        internal CompactCursorMisuseException(string message) : base("Compact cursor misuse: " + message) { }
    }

    /// <summary>
    /// Bounded cursor over one compact payload, read in place from the segments of a
    /// <see cref="BufferReader"/>. Owning, borrowed and skipping consumers all read through it and
    /// validate every value, so they refuse exactly the same damaged payloads.
    /// </summary>
    /// <remarks>
    /// <see cref="Read"/> opens the payload, runs a consumer and closes the payload. The consumer calls
    /// <see cref="EnterDocument"/> once. After each successful MoveNext it calls <see cref="ReadType"/> and
    /// the read or Enter method of that type, or <see cref="SkipValue"/>; null, MinValue and MaxValue have
    /// nothing more to read. It moves every document and array it entered to the end, so a consumer that
    /// needs no more values skips the rest. Anything else throws <see cref="CompactCursorMisuseException"/>
    /// in every build. A consumer must not run user code: its exceptions would be reported as damage.
    /// The cursor belongs to its reader and is reused for the next document. It retains no page memory:
    /// values are copied out, and nothing returned points into a segment.
    /// </remarks>
    internal sealed class CompactDocumentReader
    {
        internal const int MaxDepth = 64;
        private const int RetainedNames = 256;

        /// <summary>What the consumer may do next.</summary>
        private enum Expect : byte
        {
            Closed,
            /// <summary>Move the innermost document or array on.</summary>
            Move,
            /// <summary>Read the type of the value MoveNext announced.</summary>
            Type,
            /// <summary>Read the payload of <see cref="_type"/>.</summary>
            Value,
            /// <summary>As Move, after a type without payload; skipping it is allowed too.</summary>
            MoveOrSkip
        }

        private readonly BufferReader _reader;
        private Func<SchemaCatalog> _catalog;
        private int _end;
        private uint _schemaId; // last schema referenced, for diagnostics

        // Every step gets a new stamp. The innermost open document or array holds the current one, so
        // copies, abandoned children and containers of an earlier document are recognized. Zero is none.
        private uint _current;
        private uint _lastStamp;

        private byte _depth;
        private Expect _expect;
        private BsonType _type;
        private bool _utcDate;
        private bool _reused;

        // Field names already seen, per depth: siblings reuse a set, nested documents need their own.
        private HashSet<string>[] _names;

        internal CompactDocumentReader(BufferReader reader) => _reader = reader;

        /// <summary>
        /// Read one payload whose discriminator was already read. Damage is reported as a corrupt document,
        /// also when it is in a part the consumer skipped.
        /// </summary>
        internal void Read<TConsumer>(int discriminator, Func<SchemaCatalog> catalog, bool utcDate, string collection,
            PageAddress address, ref TConsumer consumer) where TConsumer : struct, ICompactDocumentConsumer
        {
            try
            {
                Open(discriminator, catalog, utcDate);
                consumer.Read(this);
                Close();
            }
            catch (Exception ex) when (DocumentStorageCodec.IsDamage(ex))
            {
                throw DocumentStorageCodec.Corrupt(ex, collection, _schemaId, address);
            }
            finally
            {
                _expect = Expect.Closed;
            }
        }

        /// <summary>Validate the header that follows the discriminator and bound the payload.</summary>
        private void Open(int discriminator, Func<SchemaCatalog> catalog, bool utcDate)
        {
            _schemaId = 0;
            _catalog = catalog;
            _utcDate = utcDate;
            _reused = _lastStamp != 0;
            _current = 0;
            _depth = 0;
            if (discriminator != CompactDocumentWriter.Magic || _reader.ReadByte() != 1 || _reader.ReadByte() != 0)
                throw new InvalidDataException("Invalid compact magic/version/flags.");
            RequireSegment();
            var length = _reader.ReadInt32();
            if (length < 16 || length > Constants.MAX_DOCUMENT_SIZE) throw new InvalidDataException("Invalid compact document length.");
            _end = checked(_reader.Position + length - 10);
            _type = BsonType.Document;
            _expect = Expect.Value;
        }

        /// <summary>Require that the consumer read the whole document and that it used the whole payload.</summary>
        private void Close()
        {
            RequireMove(0);
            if (_reader.Position != _end) throw new InvalidDataException("Trailing compact bytes.");
        }

        /// <summary>
        /// Read a document header and return its present fields. Duplicate names are refused here
        /// unless the caller refuses them itself.
        /// </summary>
        internal CompactDocumentFields EnterDocument(bool callerRefusesDuplicates = false)
        {
            Take(BsonType.Document);
            CheckDepth();
            var depth = _depth;
            var parent = Enter();
            var id = ReadUInt32();
            if (id == 0)
            {
                var count = Require(ReadUInt16(), 3);
                return new CompactDocumentFields(this, parent, _current, count, callerRefusesDuplicates || count < 2 ? null : NamesAt(depth));
            }
            _schemaId = id;
            // A loaded schema has distinct names, so its documents cannot repeat one.
            var schema = _catalog().Get(id, unchecked((ulong)Int64()));
            var bytes = Require((schema.Fields.Length + 7) / 8);
            Span<byte> bitmap = stackalloc byte[(StorageSchema.MaxFields + 7) / 8];
            bitmap.Clear();
            _reader.Read(bitmap.Slice(0, bytes));
            var unused = schema.Fields.Length % 8;
            if (unused != 0 && (bitmap[bytes - 1] >> unused) != 0) throw new InvalidDataException("Invalid presence bitmap.");
            return new CompactDocumentFields(this, parent, _current, schema, bitmap);
        }

        /// <summary>Read an array header and return its items.</summary>
        internal CompactArrayItems EnterArray()
        {
            Take(BsonType.Array);
            var parent = Enter();
            return new CompactArrayItems(this, parent, _current, Require(Int32()));
        }

        /// <summary>Read the type of the value that MoveNext announced.</summary>
        internal BsonType ReadType()
        {
            if (_expect != Expect.Type) throw Misuse("no value is waiting for its type to be read.");
            CheckDepth();
            Fixed(1);
            _type = (BsonType)_reader.ReadByte();
            _expect = _type == BsonType.Null || _type == BsonType.MinValue || _type == BsonType.MaxValue ? Expect.MoveOrSkip : Expect.Value;
            return _type;
        }

        internal int ReadInt32() { Take(BsonType.Int32); return Int32(); }
        internal long ReadInt64() { Take(BsonType.Int64); return Int64(); }
        internal double ReadDouble() { Take(BsonType.Double); Fixed(8); return _reader.ReadDouble(); }
        internal string ReadString() { Take(BsonType.String); return _reader.ReadStrictString(Require(Int32())); }
        internal byte[] ReadBinary() { Take(BsonType.Binary); return _reader.ReadBytes(Require(Int32())); }
        internal Guid ReadGuid() { Take(BsonType.Guid); Require(16); return _reader.ReadGuid(); }
        internal ObjectId ReadObjectId() { Take(BsonType.ObjectId); Require(12); return _reader.ReadObjectId(); }

        internal decimal ReadDecimal()
        {
            Take(BsonType.Decimal);
            Fixed(16);
            // Four reads: the stored blocks can end between any two of them.
            return BufferReader.ToDecimal(Int32(), Int32(), Int32(), Int32());
        }

        internal bool ReadBoolean()
        {
            Take(BsonType.Boolean);
            Fixed(1);
            var value = _reader.ReadByte();
            if (value > 1) throw new InvalidDataException("Invalid compact boolean.");
            return value == 1;
        }

        /// <summary>
        /// Read a date as its exact instant. With <paramref name="storedLocal"/> the caller sees it as local time, which
        /// cannot name every instant: see <see cref="BsonValue.FromStoredDate"/>.
        /// </summary>
        internal DateTime ReadDateTime(out bool storedLocal)
        {
            Take(BsonType.DateTime);
            storedLocal = false;
            var ms = Int64();
            if (ms >= 253402300800000) return DateTime.MaxValue;
            if (ms <= -62135596800000) return DateTime.MinValue;
            storedLocal = !_utcDate;
            return BsonValue.UnixEpoch.AddMilliseconds(ms);
        }

        internal float[] ReadVector()
        {
            Take(BsonType.Vector);
            var vector = new float[Require(ReadUInt16(), 4)];
            _reader.Read(MemoryMarshal.AsBytes(vector.AsSpan()));
            return vector;
        }

        /// <summary>For <see cref="CompactDocumentFields"/> only.</summary>
        internal string ReadName()
        {
            var length = Require(ReadUInt16());
            // One document rarely repeats a name; a scan does.
            if (_reused) _reader.FieldNames ??= new BsonFieldNameCache();
            var name = _reader.ReadStrictName(length);
            if (name.IndexOf('\0') >= 0) throw new InvalidDataException("Invalid compact field name.");
            return name;
        }

        /// <summary>
        /// Skip the value that MoveNext announced, whether or not its type was read. Nothing is decoded,
        /// but everything decoding would refuse is refused, including invalid UTF-8.
        /// </summary>
        internal void SkipValue()
        {
            if (_expect == Expect.Type) ReadType();
            if (_expect == Expect.MoveOrSkip)
            {
                _expect = Expect.Move;
                return;
            }
            switch (_type)
            {
                case BsonType.Document:
                    var fields = EnterDocument();
                    while (fields.MoveNext()) SkipValue();
                    return;
                case BsonType.Array:
                    var items = EnterArray();
                    while (items.MoveNext()) SkipValue();
                    return;
                case BsonType.Decimal: ReadDecimal(); return;
                case BsonType.Boolean: ReadBoolean(); return;
            }
            Take(_type);
            switch (_type)
            {
                case BsonType.String: _reader.SkipStrictString(Require(Int32())); return;
                case BsonType.Binary: _reader.Skip(Require(Int32())); return;
                case BsonType.Int32: Fixed(4); _reader.Skip(4); return;
                case BsonType.Int64:
                case BsonType.Double:
                case BsonType.DateTime: Fixed(8); _reader.Skip(8); return;
                case BsonType.Guid: Require(16); _reader.Skip(16); return;
                case BsonType.ObjectId: Require(12); _reader.Skip(12); return;
                case BsonType.Vector: _reader.Skip(4 * Require(ReadUInt16(), 4)); return;
                default: throw UnknownType();
            }
        }

        /// <summary>For the containers only: announce the next field or item, and return the new stamp.</summary>
        internal uint Advance(uint stamp)
        {
            RequireMove(stamp);
            _expect = Expect.Type;
            return _current = NextStamp();
        }

        /// <summary>For the containers only: return to the parent after the last field or item.</summary>
        internal void Leave(uint stamp, uint parent)
        {
            RequireMove(stamp);
            _expect = Expect.Move;
            _current = parent;
            _depth--;
        }

        /// <summary>For the containers only: require that the container is the innermost open one.</summary>
        internal void RequireCurrent(uint stamp)
        {
            if (_expect == Expect.Closed || _current != stamp)
                throw Misuse("not the innermost open document or array, an outdated copy, or an unfinished child.");
        }

        internal static Exception Misuse(string message) => new CompactCursorMisuseException(message);

        private void RequireMove(uint stamp)
        {
            RequireCurrent(stamp);
            if (_expect != Expect.Move && _expect != Expect.MoveOrSkip) throw Misuse("the announced value was not read or skipped.");
        }

        private void Take(BsonType type)
        {
            if (_expect != Expect.Value || _type != type) throw Misuse("no value of type " + type + " is waiting to be read.");
            _expect = Expect.Move;
        }

        /// <summary>Open a container and return its parent's stamp.</summary>
        private uint Enter()
        {
            var parent = _current;
            _current = NextStamp();
            _depth++;
            return parent;
        }

        // Zero means no container, also after the counter wraps.
        private uint NextStamp() => unchecked(++_lastStamp) == 0 ? ++_lastStamp : _lastStamp;

        internal static Exception UnknownType() => new InvalidDataException("Unknown compact value type.");

        private int Int32() { Fixed(4); return _reader.ReadInt32(); }
        private long Int64() { Fixed(8); return _reader.ReadInt64(); }
        private ushort ReadUInt16() { Fixed(2); return _reader.ReadUInt16(); }
        private uint ReadUInt32() { Fixed(4); return _reader.ReadUInt32(); }

        private void CheckDepth()
        {
            if (_depth > MaxDepth) throw new InvalidDataException("Compact nesting limit.");
        }

        /// <summary>Require a stored count of items, each at least <paramref name="minimumBytes"/> long.</summary>
        private int Require(int count, int minimumBytes = 1)
        {
            if (count < 0 || count > (_end - _reader.Position) / minimumBytes)
                throw new InvalidDataException("Compact length/count exceeds payload.");
            if (count > 0) RequireSegment();
            return count;
        }

        private void Fixed(int bytes)
        {
            if (bytes > _end - _reader.Position) throw new EndOfStreamException("Unable to read beyond the end of the stream.");
            RequireSegment();
        }

        // The declared length can exceed the stored blocks. Reads that run out of segments fail in
        // BufferReader; this covers a read that would start after the last one.
        private void RequireSegment()
        {
            if (_reader.IsEOF) throw new EndOfStreamException("Compact payload ends before its declared length.");
        }

        private HashSet<string> NamesAt(int depth)
        {
            _names ??= new HashSet<string>[MaxDepth + 1];
            var names = _names[depth];
            // Clearing costs the largest size ever reached, so do not keep a huge set.
            if (names == null || names.Count > RetainedNames)
                return _names[depth] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            names.Clear();
            return names;
        }
    }
}
