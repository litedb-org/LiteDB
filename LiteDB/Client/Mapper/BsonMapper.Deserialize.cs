using System;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.ComponentModel;
using System.Globalization;

namespace LiteDB
{
    public partial class BsonMapper
    {
        #region Deserialization Hooks

        /// <summary>
        /// Delegate for deserialization callback.
        /// </summary>
        /// <param name="sender">The BsonMapper instance that triggered the deserialization.</param>
        /// <param name="target">The target type for deserialization.</param>
        /// <param name="value">The BsonValue to be deserialized.</param>
        /// <returns>The deserialized BsonValue.</returns>
        public delegate BsonValue DeserializationCallback(BsonMapper sender, Type target, BsonValue value);

        /// <summary>
        /// Gets called before deserialization of a value
        /// </summary>
        public DeserializationCallback? OnDeserialization { get; set; }

        #endregion Deserialization Hooks

        #region Basic direct .NET convert types

        // direct bson types
        private readonly HashSet<Type> _bsonTypes = new HashSet<Type>
        {
            typeof(String),
            typeof(Int32),
            typeof(Int64),
            typeof(Boolean),
            typeof(Guid),
            typeof(DateTime),
            typeof(Byte[]),
            typeof(ObjectId),
            typeof(Double),
            typeof(Decimal)
        };

        // simple convert types
        private readonly HashSet<Type> _basicTypes = new HashSet<Type>
        {
            typeof(Int16),
            typeof(UInt16),
            typeof(UInt32),
            typeof(Single),
            typeof(Char),
            typeof(Byte),
            typeof(SByte)
        };

        #endregion

        /// <summary>
        /// Deserialize a BsonDocument to entity class
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public virtual object ToObject(Type type, BsonDocument doc)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            // if T is BsonDocument, just return them
            if (type == typeof(BsonDocument)) return doc;

            return this.Deserialize(type, doc.IsProjectionValue ? doc[doc.Keys.First()] : doc);
        }

        /// <summary>
        /// Deserialize a BsonDocument to entity class
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public virtual T ToObject<T>(BsonDocument doc)
        {
            return (T)this.ToObject(typeof(T), doc);
        }

        /// <summary>
        /// Deserialize a BsonValue to .NET object typed in T
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public T Deserialize<T>(BsonValue value)
        {
            if (value == null) return default(T);

            var result = this.Deserialize(typeof(T), value);

            return (T)result;
        }

        /// <summary>
        /// Deserilize a BsonValue to .NET object based on type parameter
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        public virtual object Deserialize(Type type, BsonValue value)
        {
            var input = value;

            if (OnDeserialization is not null)
            {
                var result = this.CallOnDeserialization(type, value);
                if (result is not null)
                {
                    value = result;
                }
            }

            // null value - null returns
            if (value.IsNull) return null;

            // if is nullable, get underlying type
            if (Reflection.IsNullable(type))
            {
                type = Reflection.UnderlyingTypeOf(type);
            }

            // test if has a custom type implementation
            if (_customDeserializer.TryGetValue(type, out Func<BsonValue, object> custom))
            {
                return value.IsArray || value.IsDocument ? CallGuarded(custom, value) : custom(value);
            }

            var typeInfo = type.GetTypeInfo();

            // check if your type is already a BsonValue/BsonDocument/BsonArray
            if (type == typeof(BsonValue))
            {
                return value;
            }
            else if (type == typeof(BsonDocument))
            {
                return value.AsDocument;
            }
            else if (type == typeof(BsonArray))
            {
                return value.AsArray;
            }
            else if (type == typeof(BsonVector))
            {
                if (!value.IsVector) throw new LiteException(LiteException.MAPPING_ERROR, "A BSON {0} cannot be read as a BsonVector.", value.Type);

                // new BsonValue(object) keeps a vector without being a BsonVector
                return value as BsonVector ?? new BsonVector(value.AsVector);
            }
            // raw values to native bson values
            else if (_bsonTypes.Contains(type))
            {
                return value.RawValue;
            }

            // simple ConvertTo to basic .NET types
            else if (_basicTypes.Contains(type))
            {
                return Convert.ChangeType(value.RawValue, type);
            }

            // special cast to UInt64 to Int64
            else if (type == typeof(UInt64))
            {
                return unchecked((UInt64)value.AsInt64);
            }

            // Preserve all underlying enum bits, including UInt64 values stored as signed BSON Int64.
            else if (typeInfo.IsEnum)
            {
                if (value.IsString) return Enum.Parse(type, value.AsString);

                if (value.IsNumber) return DeserializeEnumNumber(type, value.AsInt64);
            }

            // containers call back into this method for their values
            else if (value.IsArray || value.IsDocument)
            {
                var lowStack = NestingGuard.Enter();
                try
                {
                    return this.DeserializeContainer(type, value, input);
                }
                finally
                {
                    if (lowStack) NestingGuard.Exit();
                }
            }

            // in last case, return value as-is - can cause "cast error"
            // it's used for "public object MyInt { get; set; }"
            return value.RawValue;
        }

        // Like a registered callback, but without a closure: this runs for every value.
        private BsonValue CallOnDeserialization(Type type, BsonValue value)
        {
            var lowStack = value is not null && (value.IsArray || value.IsDocument) && NestingGuard.Enter();
            try
            {
                return OnDeserialization(this, type, value);
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        // A registered callback may call the mapper for the values of its container.
        private static TResult CallGuarded<T, TResult>(Func<T, TResult> callback, T value)
        {
            var lowStack = NestingGuard.Enter();
            try
            {
                return callback(value);
            }
            finally
            {
                if (lowStack) NestingGuard.Exit();
            }
        }

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        private object DeserializeContainer(Type type, BsonValue value, BsonValue input)
        {
            // if value is array, deserialize as array
            if (value.IsArray)
            {
                // when array are from an object (like in Dictionary<string, object> { ["array"] = new string[] { "a", "b" } 
                if (type == typeof(object))
                {
                    return this.DeserializeArray(typeof(object), value.AsArray);
                }
                if (type.IsArray)
                {
                    return this.DeserializeArray(type.GetElementType(), value.AsArray);
                }
                else
                {
                    return this.DeserializeList(type, value.AsArray);
                }
            }

            // if value is document, deserialize as document
            // if type is anonymous use special handler
            if (type.IsAnonymousType())
            {
                return this.DeserializeAnonymousType(type, value.AsDocument);
            }

            var doc = value.AsDocument;
            var declaredType = type;

            // A known sealed Expando contract treats field names as data. Untyped
            // object values retain the mapper's existing _type discriminator convention.
            if (type != typeof(System.Dynamic.ExpandoObject) &&
                doc.TryGetValue("_type", out var typeField) && typeField.IsString)
            {
                var actualType = _typeNameBinder.GetType(typeField.AsString);

                if (actualType == null) throw LiteException.InvalidTypedName(typeField.AsString);

                // avoid initialize class that are not assignable 
                if (!type.IsAssignableFrom(actualType))
                {
                    throw LiteException.DataTypeNotAssignable(type.FullName, actualType.FullName);
                }

                // The resolved type may have its own registered decoder.
                // Validate assignability before allowing that callback to run.
                if (!ReferenceEquals(input, _resolvedDecoderValue) && _customDeserializer.TryGetValue(actualType, out var custom))
                {
                    return InvokeResolvedDeserializer(custom, value);
                }

                type = actualType;
            }
            // when complex type has no definition (== typeof(object)) use Dictionary<string, object> to better set values
            else if (type == typeof(object))
            {
                type = typeof(Dictionary<string, object>);
            }

            var entity = this.GetEntityMapper(type);
            entity.WaitForInitialization();

            if (!entity.PopulateMembers) return entity.CreateInstance(doc);

            using (EnterConstructorScope(entity))
            {
                var instance = CreateMappedInstance(type, entity, doc, out var complete);
                if (!complete) PopulateMappedInstance(type, declaredType, instance, doc);
                return instance;
            }
        }

        internal static object DeserializeEnumNumber(Type type, long number)
        {
            var underlyingType = Enum.GetUnderlyingType(type);

            // UInt64 enums are stored as their signed bit pattern, so every Int64 is a valid value.
            if (underlyingType == typeof(UInt64)) return Enum.ToObject(type, unchecked((UInt64)number));

            // Enum.ToObject truncates silently; the checked conversion throws OverflowException instead.
            return Enum.ToObject(type, Convert.ChangeType(number, underlyingType, CultureInfo.InvariantCulture));
        }

        // The value a resolved-type decoder is decoding on this thread. A decoder can only reach the default
        // materialisation by deserializing that same value again, which must not dispatch back to the decoder.
        [ThreadStatic]
        private static BsonValue _resolvedDecoderValue;

        private static object InvokeResolvedDeserializer(Func<BsonValue, object> custom, BsonValue value)
        {
            var outer = _resolvedDecoderValue;
            _resolvedDecoderValue = value;

            try
            {
                return custom(value);
            }
            finally
            {
                _resolvedDecoderValue = outer;
            }
        }

        /// <summary>
        /// Deserialize an array using the element mapping.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        protected virtual object DeserializeArray(Type type, BsonArray array)
        {
            var arr = Array.CreateInstance(type, array.Count);
            var idx = 0;

            foreach (var item in array)
            {
                arr.SetValue(this.Deserialize(type, item), idx++);
            }

            return arr;
        }

        /// <summary>
        /// Deserialize a collection using its declared item mapping.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        protected virtual object DeserializeList(Type type, BsonArray value)
        {
            var itemType = Reflection.GetListItemType(type);
            var enumerable = (IEnumerable)Reflection.CreateInstance(type);

            if (enumerable is IList list)
            {
                foreach (BsonValue item in value)
                {
                    list.Add(this.Deserialize(itemType, item));
                }
            }
            else
            {
                var addMethod = type.GetMethod("Add", new Type[] { itemType });

                foreach (BsonValue item in value)
                {
                    addMethod.Invoke(enumerable, new[] { this.Deserialize(itemType, item) });
                }
            }

            return enumerable;
        }

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        private object DeserializeSystemIndex(Type type, BsonDocument value)
        {
            return Activator.CreateInstance(
                type,
                GetSystemIndexField(value, "Value").AsInt32,
                GetSystemIndexField(value, "IsFromEnd").AsBoolean);
        }

        private static bool IsSystemIndexType(Type type)
        {
            return type.FullName == "System.Index" &&
                type.GetTypeInfo().IsValueType &&
                type.Assembly == typeof(object).Assembly;
        }

        private BsonValue GetSystemIndexField(BsonDocument value, string fieldName)
        {
            var resolvedFieldName = this.ResolveFieldName(fieldName);

            if (value.TryGetValue(resolvedFieldName, out var resolvedValue))
            {
                return resolvedValue;
            }

            return value[fieldName];
        }

        /// <summary>
        /// Deserialize dictionary keys and values using their declared types.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        protected virtual void DeserializeDictionary(Type keyType, Type valueType, IDictionary dict, BsonDocument value)
        {
            foreach (KeyValuePair<string, BsonValue> element in value.GetElements())
            {
                object dictKey;
                TypeConverter keyConverter = TypeDescriptor.GetConverter(keyType);
                if (keyType == typeof(DateTimeOffset) && TryReadDateTimeOffsetKey(element.Key, out var date))
                {
                    dictKey = date;
                }
                else if (keyConverter.CanConvertFrom(typeof(string)))
                {
                    // Here, we deserialize the key based on its type, even though it's a string. This is because
                    // BsonDocuments only support string keys (not BsonValue).
                    // However, if we deserialize the string representation, we can have pseudo-support for key types like GUID.
                    // See https://github.com/litedb-org/LiteDB/issues/546
                    dictKey = keyConverter.ConvertFromInvariantString(element.Key);
                }
                else
                {
                    // Some types (e.g. System.Collections.Hashtable) can't be converted using TypeDescriptor
                    dictKey = Convert.ChangeType(element.Key, keyType);
                }

                object dictValue = Deserialize(valueType, element.Value);

                dict[dictKey] = dictValue;
            }
        }

        /// <summary>
        /// The round-trip format, or the spelling of earlier versions: they wrote the current culture, which is most
        /// likely still the reader's. "03.04.2024" and "03/04/2024" are valid, but other dates, in the invariant culture.
        /// </summary>
        private static bool TryReadDateTimeOffsetKey(string key, out DateTimeOffset date) =>
            DateTimeOffset.TryParseExact(key, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) ||
            DateTimeOffset.TryParse(key, CultureInfo.CurrentCulture, DateTimeStyles.None, out date);

        /// <summary>
        /// Populate a mapped object from its BSON fields.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        protected virtual void DeserializeObject(Type type, object obj, BsonDocument value)
        {
            var entity = this.GetEntityMapper(type);
            var constructed = GetConstructorMembers(obj);
            foreach (var member in entity.Members.Where(x => x.Setter != null))
            {
                if (!value.TryGetValue(member.FieldName, out var val)) continue;

                if (constructed != null && constructed.TryGetArgument(member, value, out var item))
                {
                    if (HoldsValue(member, obj, item)) continue;
                }
                else
                {
                    item = DeserializeMember(type, member, val);
                }

                this.SetMember(type, member, obj, item, val);
            }
        }

        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
        [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
        private object DeserializeAnonymousType(Type type, BsonDocument value)
        {
            var args = new List<object>();
            var ctor = type.GetConstructors()[0];

            foreach (var par in ctor.GetParameters())
            {
                var arg = this.Deserialize(par.ParameterType, value[par.Name]);

                //  if name is Id and arg is null, look for _id
                if (arg == null && StringComparer.OrdinalIgnoreCase.Equals(par.Name, "Id") && value.TryGetValue("_id", out var id))
                {
                    arg = this.Deserialize(par.ParameterType, id);
                }

                args.Add(arg);
            }

            var obj = Activator.CreateInstance(type, args.ToArray());

            return obj;
        }
    }
}
