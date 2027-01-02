using System;
using System.Runtime.InteropServices;

namespace LiteDB.Engine
{
    /// <summary>One stored value without a box. It owns what it refers to; nothing in it points into a page.</summary>
    internal struct MappedValue
    {
        /// <summary>
        /// The object of a string, binary or ObjectId; otherwise the complete <see cref="BsonValue"/> of a type
        /// without a form of its own here. Null for scalars, for arrays kept as items and for nested entities.
        /// </summary>
        internal object Reference;

        internal MappedBits Bits;

        internal BsonType Type;

        /// <summary>Whether the document has the field at all.</summary>
        internal bool IsPresent;

        /// <summary>Whether what the value contains has places of its own: an array kept as items or a nested entity.</summary>
        internal readonly bool IsContainer => Reference == null && (Type == BsonType.Array || Type == BsonType.Document);

        internal void Set(BsonType type) { Type = type; IsPresent = true; }
        internal void SetObject(BsonType type, object reference) { this.Set(type); Reference = reference; }
        internal void SetBits(BsonType type, long value) { this.Set(type); Bits.Int64 = value; }
        internal void Set(double value) { this.Set(BsonType.Double); Bits.Double = value; }
        internal void Set(decimal value) { this.Set(BsonType.Decimal); Bits.Decimal = value; }
        internal void Set(Guid value) { this.Set(BsonType.Guid); Bits.Guid = value; }
        
        /// <summary>A date as its exact instant, which is read as local time when <paramref name="storedLocal"/> is set.</summary>
        internal void Set(DateTime value, bool storedLocal) { this.Set(BsonType.DateTime); Bits.DateTime = value; Bits.StoredLocal = storedLocal; }

        internal readonly DateTime AsDateTime => Bits.StoredLocal ? Bits.DateTime.ToLocalTime() : Bits.DateTime;

        /// <summary>The value as a complete object, for the types the generated reader has no form for.</summary>
        internal void SetBson(BsonValue value) => this.SetObject(value.Type, value);
    }

    /// <summary>
    /// The bits of a scalar, or the positions of other values: the first item of an array and the number of items, or
    /// the first field of a nested entity. Either can itself be an item and then has the position of the next one.
    /// </summary>
    [StructLayout(LayoutKind.Explicit)]
    internal struct MappedBits
    {
        [FieldOffset(0)] internal long Int64;
        [FieldOffset(0)] internal double Double;
        [FieldOffset(0)] internal decimal Decimal;
        [FieldOffset(0)] internal Guid Guid;
        [FieldOffset(0)] internal DateTime DateTime;
        /// <summary>The date is a stored instant that is shown as local time. Local time alone cannot name every instant.</summary>
        [FieldOffset(8)] internal bool StoredLocal;
        [FieldOffset(0)] internal int First;
        [FieldOffset(4)] internal int Count;
        [FieldOffset(8)] internal int Next;
    }
}
