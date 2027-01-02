using System;
using System.Collections;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class BsonMapper
    {
        /// <summary>
        /// Serialize a entity class to BsonDocument
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        public virtual BsonDocument ToDocument(Type type, object entity)
        {
            if (entity == null) throw new ArgumentNullException(nameof(entity));

            // if object is BsonDocument, just return them
            if (entity is BsonDocument) return (BsonDocument)(object)entity;

            var value = this.Serialize(type, entity, 0);
            if (value == null || !value.IsDocument)
            {
                Reachability.Sometimes("refusal:mapper-root-not-document");
                throw new LiteException(LiteException.MAPPING_ERROR,
                    "Type '{0}' cannot be mapped as a root document (serialized as {1}). Use a document DTO or RegisterType with a document serializer.",
                    entity.GetType().FullName, value?.Type.ToString() ?? "null");
            }
            return value.AsDocument;
        }

        /// <summary>
        /// Serialize a entity class to BsonDocument
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        public virtual BsonDocument ToDocument<T>(T entity)
        {
            return this.ToDocument(typeof(T), entity)?.AsDocument;
        }

        /// <summary>
        /// Serialize to BsonValue any .NET object based on T type (using mapping rules)
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        public BsonValue Serialize<T>(T obj)
        {
            return this.Serialize(typeof(T), obj, 0);
        }

        /// <summary>
        /// Serialize to BsonValue any .NET object based on type parameter (using mapping rules)
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        public BsonValue Serialize(Type type, object obj)
        {
            return this.Serialize(type, obj, 0);
        }

        /// <summary>
        /// Serialize a value using its declared type and current nesting depth.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        public virtual BsonValue Serialize(Type type, object obj, int depth)
        {
            if (++depth > MaxDepth) throw LiteException.DocumentMaxDepth(MaxDepth, type);

            if (obj == null) return BsonValue.Null;

            // if is already a bson value
            if (obj is BsonValue bsonValue) return bsonValue;

            // check if is a custom type
            else if (_customSerializer.TryGetValue(type, out var custom) || _customSerializer.TryGetValue(obj.GetType(), out custom))
            {
                return CallGuarded(custom, obj);
            }
            // Preserve the virtual object-mapping hook as well as registered
            // serializers; the base implementation declines runtime metadata.
            else if (obj is Delegate || obj is MemberInfo)
            {
                return (BsonValue)this.SerializeObject(type, obj, depth) ?? BsonValue.Null;
            }
            // test string - mapper has some special options
            else if (obj is String)
            {
                var str = this.TrimWhitespace ? (obj as String).Trim() : (String)obj;

                if (this.EmptyStringToNull && str.Length == 0)
                {
                    return BsonValue.Null;
                }
                else
                {
                    return new BsonValue(str);
                }
            }
            // basic Bson data types (cast datatype for better performance optimization)
            else if (obj is Int32) return new BsonValue((Int32)obj);
            else if (obj is Int64) return new BsonValue((Int64)obj);
            else if (obj is Double) return new BsonValue((Double)obj);
            else if (obj is Decimal) return new BsonValue((Decimal)obj);
            // CLR array type-equivalence makes byte[], sbyte[], and byte-backed
            // enum arrays pass `is Byte[]`. Only a typed enum-array contract has
            // enough information to safely opt into BSON Array (#2376).
            else if (obj is Byte[] bytes && ShouldSerializeAsBinary(type, obj.GetType())) return new BsonValue(bytes);
            else if (obj is ObjectId) return new BsonValue((ObjectId)obj);
            else if (obj is Guid) return new BsonValue((Guid)obj);
            else if (obj is Boolean) return new BsonValue((Boolean)obj);
            else if (obj is DateTime) return new BsonValue((DateTime)obj);
            // basic .net type to convert to bson
            else if (obj is Int16 || obj is UInt16 || obj is Byte || obj is SByte)
            {
                return new BsonValue(Convert.ToInt32(obj));
            }
            else if (obj is UInt32)
            {
                return new BsonValue(Convert.ToInt64(obj));
            }
            else if (obj is UInt64)
            {
                var ulng = ((UInt64)obj);
                var lng = unchecked((Int64)ulng);

                return new BsonValue(lng);
            }
            else if (obj is Single)
            {
                return new BsonValue(Convert.ToDouble(obj));
            }
            else if (obj is Char)
            {
                return new BsonValue(obj.ToString());
            }
            else if (obj is Enum)
            {
                if (EnumAsInteger)
                {
                    var underlyingType = Enum.GetUnderlyingType(obj.GetType());
                    // Match integer mapping, including UInt64's lossless signed BSON bit representation.
                    if (underlyingType == typeof(UInt64)) return new BsonValue(unchecked((Int64)Convert.ToUInt64(obj)));
                    if (underlyingType == typeof(Int64) || underlyingType == typeof(UInt32)) return new BsonValue(Convert.ToInt64(obj));
                    return new BsonValue(Convert.ToInt32(obj));
                }
                else
                {
                    return new BsonValue(obj.ToString());
                }
            }
            // everything else holds values that come back to this method
            else
            {
                var lowStack = NestingGuard.Enter();
                try
                {
                    return this.SerializeContainer(type, obj, depth);
                }
                finally
                {
                    if (lowStack) NestingGuard.Exit();
                }
            }
        }

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        private BsonValue SerializeContainer(Type type, object obj, int depth)
        {
            // for dictionary
            if (obj is IDictionary dict)
            {
                var dictionaryType = type == typeof(object) ? obj.GetType() : type;
                // Non-generic declarations historically used object/object BSON shapes.
                Reflection.GetDictionaryTypes(dictionaryType.GetTypeInfo().IsGenericType ? dictionaryType : typeof(IDictionary),
                    out var keyType, out var valueType);

                return SerializeDictionary(keyType, valueType, dict, depth);
            }
            else if (obj is System.Dynamic.ExpandoObject expando && (type == typeof(object) || Reflection.IsDictionary(type)))
            {
                return SerializeExpando(expando, depth);
            }
            // check if is a list or array
            else if (obj is IEnumerable)
            {
                return SerializeArray(GetListItemType(type, obj), obj as IEnumerable, depth);
            }
            // otherwise serialize as a plain object
            else
            {
                return SerializeObject(type, obj, depth);
            }
        }

        /// <summary>
        /// Resolve the item type while retaining the declared collection contract.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        protected virtual Type GetListItemType(Type type, object value)
        {
            return Reflection.GetListItemType(type);
        }

        /// <summary>
        /// Serialize the items in an enumerable value.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        protected virtual BsonArray SerializeArray(Type type, IEnumerable array, int depth)
        {
            BsonArray bsonArray = [];

            foreach (object item in array)
            {
                bsonArray.Add(Serialize(type, item, depth));
            }

            return bsonArray;
        }

        private static bool ShouldSerializeAsBinary(Type declaredType, Type runtimeType)
        {
            var runtimeElementType = runtimeType.GetElementType();

            if (runtimeElementType == null || runtimeElementType.GetTypeInfo().IsEnum == false)
            {
                return true;
            }

            if (declaredType == typeof(Byte[]))
            {
                return true;
            }

            return Reflection.GetListItemType(declaredType) == typeof(object);
        }

        /// <summary>
        /// Serialize dictionary keys and values using their declared types.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        protected virtual BsonDocument SerializeDictionary(Type keyType, Type valueType, IDictionary dict, int depth)
        {
            BsonDocument bsonDocument = [];

            foreach (object key in dict.Keys)
            {
                object value = dict[key];

                // Keys must be serialized culture-invariantly so they round-trip through
                // DeserializeDictionary, which parses keys with ConvertFromInvariantString.
                // (e.g. a double key 9.9 must be stored as "9.9", never "9,9" under de-DE.)
                string stringKey;
                if (key is DateTime dateKey)
                {
                    stringKey = dateKey.ToString("o", CultureInfo.InvariantCulture) ?? string.Empty;
                }
                else if (key is DateTimeOffset dateTimeOffsetKey)
                {
                    stringKey = dateTimeOffsetKey.ToString("o", CultureInfo.InvariantCulture);
                }
                else
                {
                    var converterType = keyType == typeof(object) ? key.GetType() : keyType;
                    var keyConverter = TypeDescriptor.GetConverter(converterType);
                    var enumConverter = keyConverter.GetType() == typeof(NullableConverter)
                        ? ((NullableConverter)keyConverter).UnderlyingTypeConverter
                        : keyConverter;
                    // The default EnumConverter rejects unnamed values that the reader accepts.
                    // Unwrap only the default nullable wrapper; honor custom converters at either level.
                    stringKey = key is Enum && enumConverter.GetType() == typeof(EnumConverter)
                        ? key.ToString()
                        : keyConverter.CanConvertTo(typeof(string))
                            ? keyConverter.ConvertToInvariantString(key) ?? string.Empty
                            : Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty;
                }

                if (bsonDocument.ContainsKey(stringKey))
                {
                    throw DuplicateDictionaryKey(stringKey);
                }

                BsonValue bsonValue = Serialize(valueType, value, depth);
                bsonDocument[stringKey] = bsonValue;
            }

            return bsonDocument;
        }

        private static LiteException DuplicateDictionaryKey(string key) =>
            new LiteException(0, $"Dictionary keys serialize to the same BSON field name '{key}'.");

        /// <summary>
        /// Serialize the mapped members of an object. The default returns null for runtime metadata and delegates.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        protected virtual BsonDocument SerializeObject(Type type, object obj, int depth)
        {
            if (obj is Delegate || obj is MemberInfo) return null;

            var t = obj.GetType();
            var entity = this.GetEntityMapper(t);
            entity.WaitForInitialization();
            var doc = BsonDocument.WithCapacity(entity.Members.Count + (type != t ? 1 : 0));

            // adding _type only where property Type is not same as object instance type
            if (type != t)
            {
                doc["_type"] = SerializeTypeName(t);
            }

            // Member maps remain mutable: inspect each getter at the point of use.
            foreach (var member in entity.Members)
            {
                if (member.Getter != null) this.SerializeMember(doc, member, obj, depth);
            }

            return doc;
        }

        /// <summary>
        /// Returns the name of the given type for serialization (type discriminator).
        /// </summary>
        internal BsonValue SerializeTypeName(Type type)
        {
            return new BsonValue(_typeNameBinder.GetName(type));
        }
    }
}
