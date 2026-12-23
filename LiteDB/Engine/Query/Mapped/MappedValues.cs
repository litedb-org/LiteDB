using System;
using System.Collections.Generic;

namespace LiteDB.Engine
{
    /// <summary>
    /// The mapped fields of one document, reused for the next one. Items of arrays are kept in one list
    /// for the whole document, so that an array allocates nothing before the entity's own collection.
    /// </summary>
    internal sealed class MappedValues
    {
        private readonly MappedValue[] _fields;
        private MappedValue[] _items = Array.Empty<MappedValue>();
        private int _itemCount;
        private HashSet<string> _unmapped;

        internal MappedValues(MappedFields fields)
        {
            Fields = fields;
            _fields = new MappedValue[fields.Count];
        }

        internal MappedFields Fields { get; }

        internal ref MappedValue this[int field] => ref _fields[field];

        /// <summary>Forget the previous document, including everything it refers to.</summary>
        internal void Clear()
        {
            Array.Clear(_fields, 0, _fields.Length);
            Array.Clear(_items, 0, _itemCount);
            _itemCount = 0;
            _unmapped?.Clear();
        }

        /// <summary>Remember a stored field the entity does not have. False when the document repeats it.</summary>
        internal bool AddUnmapped(string name) => (_unmapped ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(name);

        /// <summary>Start an array: the items added from here on belong to it.</summary>
        internal void BeginItems(ref MappedValue array)
        {
            array.Set(BsonType.Array);
            array.Bits.First = _itemCount;
        }

        internal void EndItems(ref MappedValue array) => array.Bits.Count = _itemCount - array.Bits.First;

        /// <summary>
        /// Add an empty item. The list doubles as items are read, so a damaged count reserves nothing.
        /// The reference is valid until the next item is added.
        /// </summary>
        internal ref MappedValue AddItem()
        {
            if (_itemCount == _items.Length) Array.Resize(ref _items, Math.Max(8, _itemCount * 2));
            return ref _items[_itemCount++];
        }

        /// <summary>The items of an array. Any other value fails like the Count of its AsArray property.</summary>
        internal ArraySegment<MappedValue> ItemsOf(in MappedValue value)
        {
            var count = value.Type == BsonType.Array ? value.Bits.Count : this.ToBson(value).AsArray.Count;
            return new ArraySegment<MappedValue>(_items, value.Bits.First, count);
        }

        internal string ToText(in MappedValue value) =>
            value.Type == BsonType.String ? (string)value.Reference : this.ToBson(value).AsString;

        /// <summary>The value the document would hold for this field; null for a missing field.</summary>
        internal BsonValue ToBson(in MappedValue value)
        {
            if (!value.IsPresent) return BsonValue.Null;
            switch (value.Type)
            {
                case BsonType.Null: return BsonValue.Null;
                case BsonType.Int32: return (int)value.Bits.Int64;
                case BsonType.Int64: return value.Bits.Int64;
                case BsonType.Double: return value.Bits.Double;
                case BsonType.Decimal: return value.Bits.Decimal;
                case BsonType.Boolean: return value.Bits.Int64 != 0;
                case BsonType.DateTime: return value.Bits.DateTime;
                case BsonType.Guid: return value.Bits.Guid;
                case BsonType.String: return (string)value.Reference;
                case BsonType.Binary: return (byte[])value.Reference;
                case BsonType.ObjectId: return (ObjectId)value.Reference;
                case BsonType.Array when value.Reference == null:
                    var items = new List<BsonValue>(value.Bits.Count);
                    for (var i = 0; i < value.Bits.Count; i++) items.Add(this.ToBson(_items[value.Bits.First + i]));
                    return new BsonArray(items, true);
                default: return (BsonValue)value.Reference;
            }
        }
    }
}
