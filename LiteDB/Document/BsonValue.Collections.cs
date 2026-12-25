using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace LiteDB
{
    public partial class BsonValue
    {
        #region Index "this" property

        /// <summary>
        /// Get/Set a field for document. Fields are case sensitive - Works only when value are document
        /// </summary>
        public virtual BsonValue this[string name]
        {
            get
            {
                if (this.IsDocument) return this.AsDocument[name];

                throw new InvalidOperationException("Cannot access non-document type value on " + this.RawValue);
            }
            set
            {
                if (this.IsDocument)
                {
                    this.AsDocument[name] = value;
                    return;
                }

                throw new InvalidOperationException("Cannot access non-document type value on " + this.RawValue);
            }
        }

        /// <summary>
        /// Get/Set value in array position. Works only when value are array
        /// </summary>
        public virtual BsonValue this[int index]
        {
            get
            {
                if (this.IsArray) return this.AsArray[index];

                throw new InvalidOperationException("Cannot access non-array type value on " + this.RawValue);
            }
            set
            {
                if (this.IsArray)
                {
                    this.AsArray[index] = value;
                    return;
                }

                throw new InvalidOperationException("Cannot access non-array type value on " + this.RawValue);
            }
        }

        #endregion

        #region Convert collection types

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        public BsonArray AsArray => this is BsonArray array
            ? array
            : this.IsArray ? this.RawValue as BsonArray : null;

        [DebuggerBrowsable(DebuggerBrowsableState.Never)]
        public BsonDocument AsDocument => this is BsonDocument document
            ? document
            : this.IsDocument ? this.RawValue as BsonDocument : null;

        #endregion

        #region Collection hash codes

        public override int GetHashCode()
        {
            return GetEqualityHashCode(this);
        }

        private static int GetEqualityHashCode(BsonValue value)
        {
            if (value.IsNumber)
            {
                return BsonNumberComparison.GetHashCode(value);
            }

            switch (value.Type)
            {
                case BsonType.Array: return GetArrayHashCode(value.AsArray);
                case BsonType.Document: return GetDocumentHashCode(value.AsDocument);
                case BsonType.Binary: return GetSequenceHashCode(value.Type, value.AsBinary);
                case BsonType.Vector: return GetSequenceHashCode(value.Type, value.AsVector);
                case BsonType.DateTime:
                    var date = value.AsDateTime;
                    if (date.Kind != DateTimeKind.Utc) date = date.ToUniversalTime();
                    return CombineHashCodes(value.Type.GetHashCode(), date.Ticks.GetHashCode());
                default:
                    return CombineHashCodes(value.Type.GetHashCode(), value.RawValue?.GetHashCode() ?? 0);
            }
        }

        private static BsonValue ConvertCollection(object value, out BsonType type)
        {
            // test first for dictionary (because IDictionary implements IEnumerable)
            if (value is System.Collections.IDictionary dictionary)
            {
                var dict = new Dictionary<string, BsonValue>(StringComparer.OrdinalIgnoreCase);

                foreach (var key in dictionary.Keys)
                {
                    dict[key.ToString()] = new BsonValue(dictionary[key]);
                }

                type = BsonType.Document;
                return new BsonDocument(dict, true);
            }

            if (value is System.Collections.IEnumerable enumerable)
            {
                var list = new List<BsonValue>();

                foreach (var x in enumerable)
                {
                    list.Add(new BsonValue(x));
                }

                type = BsonType.Array;
                return new BsonArray(list, true);
            }

            throw new InvalidCastException("Value is not a valid BSON data type - Use Mapper.ToDocument for more complex types converts");
        }

        private static int GetArrayHashCode(BsonArray array)
        {
            var lowStack = NestingGuard.Enter();
            try
            {
                var hash = CombineHashCodes(BsonType.Array.GetHashCode(), array.Count);

                foreach (var value in array)
                {
                    hash = CombineHashCodes(hash, GetEqualityHashCode(value));
                }

                return hash;
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        private static int GetDocumentHashCode(BsonDocument document)
        {
            var lowStack = NestingGuard.Enter();
            try
            {
                var elementsHash = 0;

                foreach (var element in document)
                {
                    var elementHash = CombineHashCodes(
                        StringComparer.OrdinalIgnoreCase.GetHashCode(element.Key),
                        GetEqualityHashCode(element.Value));
                    elementsHash = unchecked(elementsHash + elementHash);
                }

                return CombineHashCodes(
                    CombineHashCodes(BsonType.Document.GetHashCode(), document.Count),
                    elementsHash);
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        private static int GetSequenceHashCode<T>(BsonType type, T[] values)
        {
            var hash = CombineHashCodes(type.GetHashCode(), values.Length);

            foreach (var value in values)
            {
                hash = CombineHashCodes(hash, value.GetHashCode());
            }

            return hash;
        }

        private static int CombineHashCodes(int left, int right)
        {
            return unchecked(37 * (37 * 17 + left) + right);
        }

        #endregion

    }
}
