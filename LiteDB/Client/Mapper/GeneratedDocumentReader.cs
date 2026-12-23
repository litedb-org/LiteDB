using System;
using System.Collections.Generic;
using LiteDB.Engine;

namespace LiteDB
{
    /// <summary>
    /// The stored values of one document, for the read method of a source-generated entity map.
    /// Only generated code should use this type.
    /// </summary>
    /// <remarks>
    /// Fields are addressed by their position in the field names the map was created with. Every read converts
    /// like the <see cref="BsonValue"/> property of the same name and fails with the same exceptions.
    /// The values belong to the current document: the reader refuses to be used outside the read method.
    /// </remarks>
    public sealed class GeneratedDocumentReader
    {
        private readonly MappedValues _values;

        internal GeneratedDocumentReader(MappedValues values) => _values = values;

        /// <summary>Set while the read method runs.</summary>
        internal bool Active { get; set; }

        /// <summary>Whether the document has the field with a value other than null.</summary>
        /// <param name="field">The position of the field.</param>
        public bool HasValue(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.HasValue");
            ref var value = ref this.At(field);
            return value.IsPresent && value.Type != BsonType.Null;
        }

        /// <summary>Whether the document has the field and its value is null.</summary>
        /// <param name="field">The position of the field.</param>
        public bool IsNull(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.IsNull");
            ref var value = ref this.At(field);
            return value.IsPresent && value.Type == BsonType.Null;
        }

        /// <summary>Whether the document has the field and its value is a string.</summary>
        /// <param name="field">The position of the field.</param>
        public bool IsString(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.IsString");
            ref var value = ref this.At(field);
            return value.IsPresent && value.Type == BsonType.String;
        }

        /// <summary>Reads a field as a value of its own, for types without a dedicated method.</summary>
        /// <param name="field">The position of the field.</param>
        public BsonValue ReadValue(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadValue");
            return _values.ToBson(this.At(field));
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsBoolean"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public bool ReadBoolean(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadBoolean");
            ref var value = ref this.At(field);
            return value.Type == BsonType.Boolean ? value.Bits.Int64 != 0 : _values.ToBson(value).AsBoolean;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsInt32"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public int ReadInt32(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadInt32");
            ref var value = ref this.At(field);
            return value.Type == BsonType.Int32 ? (int)value.Bits.Int64 : _values.ToBson(value).AsInt32;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsInt64"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public long ReadInt64(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadInt64");
            ref var value = ref this.At(field);
            return value.Type == BsonType.Int64 || value.Type == BsonType.Int32 ? value.Bits.Int64 : _values.ToBson(value).AsInt64;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsDouble"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public double ReadDouble(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadDouble");
            ref var value = ref this.At(field);
            return value.Type == BsonType.Double ? value.Bits.Double : _values.ToBson(value).AsDouble;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsDecimal"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public decimal ReadDecimal(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadDecimal");
            ref var value = ref this.At(field);
            return value.Type == BsonType.Decimal ? value.Bits.Decimal : _values.ToBson(value).AsDecimal;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsString"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public string ReadString(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadString");
            return _values.ToText(this.At(field));
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsBinary"/>. The array belongs to the caller.</summary>
        /// <param name="field">The position of the field.</param>
        public byte[] ReadBinary(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadBinary");
            ref var value = ref this.At(field);
            return value.Type == BsonType.Binary ? (byte[])value.Reference : _values.ToBson(value).AsBinary;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsDateTime"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public DateTime ReadDateTime(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadDateTime");
            ref var value = ref this.At(field);
            return value.Type == BsonType.DateTime ? value.Bits.DateTime : _values.ToBson(value).AsDateTime;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsGuid"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public Guid ReadGuid(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadGuid");
            ref var value = ref this.At(field);
            return value.Type == BsonType.Guid ? value.Bits.Guid : _values.ToBson(value).AsGuid;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsObjectId"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public ObjectId ReadObjectId(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadObjectId");
            ref var value = ref this.At(field);
            return value.Type == BsonType.ObjectId ? (ObjectId)value.Reference : _values.ToBson(value).AsObjectId;
        }

        /// <summary>Reads an array of strings and nulls as a new list.</summary>
        /// <param name="field">The position of the field.</param>
        public List<string> ReadStringList(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadStringList");
            var items = _values.ItemsOf(this.At(field));
            var list = new List<string>(items.Count);
            for (var i = 0; i < items.Count; i++) list.Add(_values.ToText(items.Array[items.Offset + i]));
            return list;
        }

        /// <summary>Reads an array of strings and nulls as a new array.</summary>
        /// <param name="field">The position of the field.</param>
        public string[] ReadStringArray(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadStringArray");
            var items = _values.ItemsOf(this.At(field));
            var array = new string[items.Count];
            for (var i = 0; i < array.Length; i++) array[i] = _values.ToText(items.Array[items.Offset + i]);
            return array;
        }

        private ref MappedValue At(int field)
        {
            if (!this.Active) throw new InvalidOperationException("A generated document reader is only valid inside the read method it was passed to.");
            return ref _values[field];
        }
    }
}
