using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>The field names a generated entity reads, by position. Shared by all queries of its map.</summary>
    internal sealed class MappedFields
    {
        private readonly string[] _names;
        private readonly byte[][] _ascii;
        private readonly Dictionary<string, int> _positions;

        internal MappedFields(string[] names)
        {
            _names = (string[])names.Clone();
            _ascii = new byte[_names.Length][];
            _positions = new Dictionary<string, int>(_names.Length, StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < _names.Length; i++)
            {
                var name = _names[i] ?? throw new ArgumentException("A generated entity map cannot have a field without a name.", nameof(names));
                if (_positions.ContainsKey(name)) throw new ArgumentException($"A generated entity map cannot have the field '{name}' twice.", nameof(names));
                _positions.Add(name, i);
                _ascii[i] = ToAscii(name);
            }
        }

        internal int Count => _names.Length;

        /// <summary>The stored bytes of a name, or null for one that must be compared as text.</summary>
        internal byte[] AsciiName(int field) => _ascii[field];

        /// <summary>
        /// Position of a stored name, or -1 when the entity does not have it. <paramref name="expected"/> is only a
        /// hint: documents written by the same map have their fields in this order.
        /// </summary>
        internal int Find(string name, int expected)
        {
            if (expected < _names.Length && string.Equals(_names[expected], name, StringComparison.Ordinal)) return expected;
            return _positions.TryGetValue(name, out var field) ? field : -1;
        }

        private static byte[] ToAscii(string name)
        {
            var bytes = new byte[name.Length];
            for (var i = 0; i < bytes.Length; i++)
            {
                if (name[i] == 0 || name[i] > 127) return null;
                bytes[i] = (byte)name[i];
            }
            return bytes;
        }
    }
}
