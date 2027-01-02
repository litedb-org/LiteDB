using System;
using System.Collections.Generic;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// The mapped values of one document, reused for the next one. The fields of the entity come first. Items of
    /// arrays and the stored fields of nested entities follow in the same list, so that reading them allocates
    /// nothing before the entity's own objects. A field that a nested entity does not have stored takes only an
    /// index, because an array can hold many entities of which each has few of its fields.
    /// </summary>
    internal sealed class MappedValues
    {
        /// <summary>Positions from here on belong to the fields of nested entities.</summary>
        private const int FirstEntityField = 1 << 30;

        /// <summary>
        /// What a field that is not stored reads as. All documents share it, which is why reading gives read-only
        /// references: a place for it in every list would cost each query as much as another field.
        /// </summary>
        private static readonly MappedValue Missing = default;

        private MappedValue[] _values;
        private int _count;

        /// <summary>For each field of the nested entities the index of its value, or zero when it is not stored.</summary>
        private int[] _entityFields = Array.Empty<int>();
        private int _entityFieldCount;
        private HashSet<string> _unmapped;

        internal MappedValues(MappedFields fields)
        {
            Fields = fields;
            _count = fields.Count;
            _values = new MappedValue[_count];
        }

        internal MappedFields Fields { get; }

        /// <summary>The value at a position. The reference is valid until another value is added.</summary>
        internal ref readonly MappedValue this[int position]
        {
            get
            {
                if (position >= FirstEntityField && position - FirstEntityField < _entityFieldCount)
                {
                    position = _entityFields[position - FirstEntityField];
                    if (position == 0) return ref Missing;
                }

                if ((uint)position >= (uint)_count) throw new ArgumentOutOfRangeException(nameof(position), position, "The document has no value at this position.");
                return ref _values[position];
            }
        }

        /// <summary>
        /// The place of an item, or of a field after <see cref="BeginField"/>, to put its value in. The reference is
        /// valid until another value is added.
        /// </summary>
        internal ref MappedValue Edit(int position)
        {
            if (position >= FirstEntityField)
            {
                position = _entityFields[position - FirstEntityField];
                DEBUG(position > 0, "a field of a nested entity must have its place before it gets a value");
            }

            return ref _values[position];
        }

        /// <summary>Forget the previous document, including everything it refers to.</summary>
        internal void Clear()
        {
            Array.Clear(_values, 0, _count);
            _count = Fields.Count;
            Array.Clear(_entityFields, 0, _entityFieldCount);
            _entityFieldCount = 0;
            _unmapped?.Clear();
        }

        /// <summary>Remember a stored field the entity does not have. False when the document repeats it.</summary>
        internal bool AddUnmapped(string name) => (_unmapped ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(name);

        /// <summary>Add empty fields for a nested entity and return the position of the first one.</summary>
        internal int AddEntity(int position, MappedFields fields)
        {
            var index = _entityFieldCount;
            _entityFieldCount = checked(index + fields.Count);
            var first = checked(FirstEntityField + index);
            if (_entityFieldCount > _entityFields.Length) Array.Resize(ref _entityFields, GetCapacity(index, _entityFieldCount));
            ref var entity = ref this.Edit(position);
            entity.Set(BsonType.Document);
            entity.Bits.First = first;
            return first;
        }

        /// <summary>
        /// Prepare a field for the value that is read next. The value of a repeated field is replaced. The field of
        /// a nested entity gets its place in the list here.
        /// </summary>
        internal void BeginField(int position)
        {
            if (position >= FirstEntityField && _entityFields[position - FirstEntityField] == 0)
            {
                _entityFields[position - FirstEntityField] = this.Add();
                return;
            }

            this.Edit(position) = default;
        }

        internal void BeginItems(int array) => this.Edit(array).Set(BsonType.Array);

        /// <summary>
        /// Add an empty item to an array and return its position. What an item contains lies between it and the next
        /// one, so such an item is linked to it. The list doubles as items are read, so a damaged count reserves nothing.
        /// </summary>
        internal int AddItem(int array, int previous)
        {
            var item = this.Add();
            ref var value = ref this.Edit(array);
            if (value.Bits.Count++ == 0) value.Bits.First = item;
            else if (_values[previous].IsContainer) _values[previous].Bits.Next = item;
            return item;
        }

        /// <summary>The position of the item that follows another one in its array.</summary>
        internal int NextItem(int item)
        {
            ref readonly var value = ref this[item];
            return value.IsContainer ? value.Bits.Next : item + 1;
        }

        private int Add()
        {
            if (_count == _values.Length) Array.Resize(ref _values, GetCapacity(_count, _count + 1));
            return _count++;
        }

        private static int GetCapacity(int count, int needed) => Math.Max(needed, Math.Max(8, count * 2));

        /// <summary>The number of items of an array. Any other value fails like the Count of its AsArray property.</summary>
        internal int CountItems(in MappedValue value) =>
            value.Type == BsonType.Array ? value.Bits.Count : this.ToBson(value).AsArray.Count;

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
                case BsonType.DateTime: return value.Bits.StoredLocal ? BsonValue.FromStoredDate(value.Bits.DateTime) : value.Bits.DateTime;
                case BsonType.Guid: return value.Bits.Guid;
                case BsonType.String: return (string)value.Reference;
                case BsonType.Binary: return (byte[])value.Reference;
                case BsonType.ObjectId: return (ObjectId)value.Reference;
                case BsonType.Array: return this.ToArray(value);
                case BsonType.Document when value.Reference == null:
                    // Fields the entity does not have were not kept, so the document cannot be given back.
                    throw new InvalidOperationException("This field holds a nested entity, which can only be read field by field.");
                default: return (BsonValue)value.Reference;
            }
        }

        private BsonArray ToArray(in MappedValue value)
        {
            var items = new List<BsonValue>(value.Bits.Count);
            var lowStack = NestingGuard.Enter();
            try
            {
                for (int i = 0, item = value.Bits.First; i < value.Bits.Count; i++, item = this.NextItem(item)) items.Add(this.ToBson(_values[item]));
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
            return new BsonArray(items, true);
        }
    }
}
