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
    /// Fields are addressed by their position in the field names the map was created with. The fields of a nested
    /// entity and the items of an array have positions of their own, which every method accepts as well. Every read
    /// converts like the <see cref="BsonValue"/> property of the same name and fails with the same exceptions.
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
            ref readonly var value = ref this.At(field);
            return value.IsPresent && value.Type != BsonType.Null;
        }

        /// <summary>Whether the document has the field and its value is null.</summary>
        /// <param name="field">The position of the field.</param>
        public bool IsNull(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.IsNull");
            ref readonly var value = ref this.At(field);
            return value.IsPresent && value.Type == BsonType.Null;
        }

        /// <summary>Whether the document has the field and its value is a string.</summary>
        /// <param name="field">The position of the field.</param>
        public bool IsString(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.IsString");
            ref readonly var value = ref this.At(field);
            return value.IsPresent && value.Type == BsonType.String;
        }

        /// <summary>Whether the document has the field and its value is a number.</summary>
        /// <param name="field">The position of the field.</param>
        public bool IsNumber(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.IsNumber");
            ref readonly var value = ref this.At(field);
            return value.IsPresent && value.Type is BsonType.Int32 or BsonType.Int64 or BsonType.Double or BsonType.Decimal;
        }

        internal bool Has(int field, BsonType type) => this.At(field).Type == type;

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
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.Boolean ? value.Bits.Int64 != 0 : _values.ToBson(value).AsBoolean;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsInt32"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public int ReadInt32(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadInt32");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.Int32 ? (int)value.Bits.Int64 : _values.ToBson(value).AsInt32;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsInt64"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public long ReadInt64(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadInt64");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.Int64 || value.Type == BsonType.Int32 ? value.Bits.Int64 : _values.ToBson(value).AsInt64;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsDouble"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public double ReadDouble(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadDouble");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.Double ? value.Bits.Double : _values.ToBson(value).AsDouble;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsDecimal"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public decimal ReadDecimal(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadDecimal");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.Decimal ? value.Bits.Decimal : _values.ToBson(value).AsDecimal;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsString"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public string ReadString(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadString");
            return _values.ToText(this.At(field));
        }

        /// <summary>Reads binary data. The array belongs to the caller.</summary>
        /// <param name="field">The position of the field.</param>
        /// <exception cref="InvalidCastException">The stored value is something else.</exception>
        public byte[] ReadBinary(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadBinary");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.Binary ? (byte[])value.Reference : (byte[])_values.ToBson(value).RawValue;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsDateTime"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public DateTime ReadDateTime(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadDateTime");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.DateTime ? value.Bits.DateTime : _values.ToBson(value).AsDateTime;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsGuid"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public Guid ReadGuid(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadGuid");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.Guid ? value.Bits.Guid : _values.ToBson(value).AsGuid;
        }

        /// <summary>Reads a field like <see cref="BsonValue.AsObjectId"/>.</summary>
        /// <param name="field">The position of the field.</param>
        public ObjectId ReadObjectId(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadObjectId");
            ref readonly var value = ref this.At(field);
            return value.Type == BsonType.ObjectId ? (ObjectId)value.Reference : _values.ToBson(value).AsObjectId;
        }

        /// <summary>Reads an array of strings and nulls as a new list.</summary>
        /// <param name="field">The position of the field.</param>
        public List<string> ReadStringList(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadStringList");
            ref readonly var value = ref this.At(field);
            var count = _values.CountItems(value);
            var list = new List<string>(count);
            for (int i = 0, item = value.Bits.First; i < count; i++, item = _values.NextItem(item)) list.Add(_values.ToText(_values[item]));
            return list;
        }

        /// <summary>Reads an array of strings and nulls as a new array.</summary>
        /// <param name="field">The position of the field.</param>
        public string[] ReadStringArray(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadStringArray");
            ref readonly var value = ref this.At(field);
            var array = new string[_values.CountItems(value)];
            for (int i = 0, item = value.Bits.First; i < array.Length; i++, item = _values.NextItem(item)) array[i] = _values.ToText(_values[item]);
            return array;
        }

        /// <summary>
        /// Reads a stored vector, or an array of numbers, as a new array. A null in an array becomes zero.
        /// </summary>
        /// <param name="field">The position of the field.</param>
        /// <exception cref="InvalidCastException">The stored value is neither.</exception>
        public float[] ReadSingleArray(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadSingleArray");
            if (this.At(field).Type == BsonType.Vector) return _values.ToBson(this.At(field)).AsVector;

            var item = this.ReadItems(field, out var count);
            var array = new float[count];
            for (var i = 0; i < count; i++)
            {
                if (i > 0) item = this.NextItem(item);
                if (this.HasValue(item)) array[i] = GeneratedConversion.ToSingle(this, item);
            }

            return array;
        }

        /// <summary>
        /// Finds the fields of a nested entity. They follow each other in the order of the field names the map has
        /// for that entity.
        /// </summary>
        /// <param name="field">The position of the field that holds the entity.</param>
        /// <returns>The position of the entity's first field.</returns>
        /// <exception cref="InvalidCastException">The stored value is not a document.</exception>
        public int ReadDocument(int field)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadDocument");
            ref readonly var value = ref this.At(field);
            if (value.Type != BsonType.Document) throw new InvalidCastException($"A stored {value.Type} cannot be read as a document.");
            if (value.Reference != null) throw new InvalidOperationException("The generated entity map does not name the fields of this nested entity.");
            return value.Bits.First;
        }

        /// <summary>Finds the items of an array. <see cref="NextItem"/> gives the position of each further one.</summary>
        /// <param name="field">The position of the field that holds the array.</param>
        /// <param name="count">The number of items.</param>
        /// <returns>The position of the first item, if there is one.</returns>
        /// <exception cref="InvalidCastException">The stored value is not an array.</exception>
        public int ReadItems(int field, out int count)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.ReadItems");
            ref readonly var value = ref this.At(field);
            if (value.Type != BsonType.Array) throw new InvalidCastException($"A stored {value.Type} cannot be read as an array.");
            count = value.Bits.Count;
            return value.Bits.First;
        }

        /// <summary>Finds the item that follows another one in its array.</summary>
        /// <param name="item">The position of an item that is not the last one.</param>
        /// <returns>The position of the next item.</returns>
        public int NextItem(int item)
        {
            Utils.Reachability.Sometimes("api:GeneratedDocumentReader.NextItem");
            this.CheckActive();
            return _values.NextItem(item);
        }

        private ref readonly MappedValue At(int field)
        {
            this.CheckActive();
            return ref _values[field];
        }

        private void CheckActive()
        {
            if (!this.Active) throw new InvalidOperationException("A generated document reader is only valid inside the read method it was passed to.");
        }
    }
}
