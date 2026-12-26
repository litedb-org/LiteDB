using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace LiteDB.Engine
{
    /// <summary>
    /// Present fields of one compact document in stored order. The consumer must read or skip each
    /// value before moving on. Mutable: keep it in a local; an outdated copy is refused.
    /// </summary>
    internal struct CompactDocumentFields
    {
        private readonly CompactDocumentReader _reader;
        private readonly uint _parent;
        private uint _stamp;
        private int _left;
        private string _name;

        // Schema documents: names and presence bits.
        private readonly string[] _fields;
        private readonly ulong _low;
        private readonly ulong _high;
        private int _slot;

        // Inline documents: each name precedes its value.
        private readonly HashSet<string> _seen;

        internal CompactDocumentFields(CompactDocumentReader reader, uint parent, uint stamp, int count, HashSet<string> seen) : this()
        {
            _reader = reader;
            _parent = parent;
            _stamp = stamp;
            _seen = seen;
            _left = Count = count;
        }

        internal CompactDocumentFields(CompactDocumentReader reader, uint parent, uint stamp, StorageSchema schema, ReadOnlySpan<byte> bitmap) : this()
        {
            _reader = reader;
            _parent = parent;
            _stamp = stamp;
            _fields = schema.Fields;
            _low = BinaryPrimitives.ReadUInt64LittleEndian(bitmap);
            _high = BinaryPrimitives.ReadUInt64LittleEndian(bitmap.Slice(8));
            for (var bits = _low; bits != 0; bits &= bits - 1) Count++;
            for (var bits = _high; bits != 0; bits &= bits - 1) Count++;
            _left = Count;
        }

        /// <summary>Number of fields the payload claims to have. Do not reserve memory for all of them.</summary>
        internal int Count { get; }

        /// <summary>Whether the document carries its own names, which it could repeat. A schema's names are distinct.</summary>
        internal bool HasOwnNames => _fields == null;

        /// <summary>Name of the current field. Not available while a nested document or array is open.</summary>
        internal string Name
        {
            get
            {
                _reader.RequireCurrent(_stamp);
                return _name ?? throw CompactDocumentReader.Misuse("no field was announced yet.");
            }
        }

        internal bool MoveNext()
        {
            if (_left == 0)
            {
                _reader.Leave(_stamp, _parent);
                return false;
            }
            _stamp = _reader.Advance(_stamp);
            _left--;
            if (_fields == null)
            {
                _name = _reader.ReadName();
                if (_seen != null && !_seen.Add(_name)) throw Duplicate();
                return true;
            }
            while (((_slot < 64 ? _low >> _slot : _high >> (_slot - 64)) & 1) == 0) _slot++;
            _name = _fields[_slot++];
            return true;
        }

        internal static Exception Duplicate() => new InvalidDataException("Duplicate compact field.");
    }
}
