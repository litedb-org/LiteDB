using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// The field names a generated entity reads, by position, and the entities nested in it. Shared by all queries
    /// of its map.
    /// </summary>
    internal sealed class MappedFields
    {
        private readonly string[] _names;
        private readonly byte[][] _ascii;
        private readonly Dictionary<string, int> _positions;

        // Null for an entity without nested ones. A type that contains itself refers to itself here.
        private MappedFields[] _nested;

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

        /// <summary>
        /// Create the fields of the first entity. <paramref name="nested"/> has, for each field of each entity, the
        /// position of the entity it holds, or 0.
        /// </summary>
        internal static MappedFields Create(string[][] entities, int[][] nested)
        {
            if (entities.Length == 0) throw new ArgumentException("A generated entity map needs the fields of its entity.", nameof(entities));
            if (nested.Length != entities.Length) throw new ArgumentException("A generated entity map needs one list of nested entities per entity.", nameof(nested));

            var all = Array.ConvertAll(entities, names => new MappedFields(names ?? throw new ArgumentException("A generated entity map cannot have an entity without fields.", nameof(entities))));
            for (var i = 0; i < all.Length; i++)
            {
                if (nested[i] == null || nested[i].Length != all[i].Count) throw new ArgumentException("A generated entity map needs one nested entity, or 0, per field.", nameof(nested));
                if (!Array.Exists(nested[i], entity => entity != 0)) continue;
                all[i]._nested = Array.ConvertAll(nested[i], entity =>
                    entity == 0 ? null :
                    entity > 0 && entity < all.Length ? all[entity] :
                    throw new ArgumentException("A generated entity map refers to a nested entity it does not have.", nameof(nested)));
            }
            return all[0];
        }

        internal int Count => _names.Length;

        /// <summary>The entity a field holds, directly or in arrays, or null. Its documents are read field by field.</summary>
        internal MappedFields Nested(int field) => _nested?[field];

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
