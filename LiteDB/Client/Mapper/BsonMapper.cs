using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// Class that converts your entity class to/from BsonDocument
    /// If you prefer use a new instance of BsonMapper (not Global), be sure cache this instance for better performance
    /// Serialization rules:
    ///     - Classes must be "public" with a public constructor (without parameters)
    ///     - Properties must have public getter (can be read-only)
    ///     - Entity class must have Id property, [ClassName]Id property or [BsonId] attribute
    ///     - No circular references
    ///     - Fields are not valid
    ///     - IList, Array supports
    ///     - IDictionary supports (Key must be a simple datatype - converted by ChangeType)
    /// </summary>
    public partial class BsonMapper
    {
        #region Properties
        /// <summary>
        /// Map serializer/deserialize for custom types
        /// </summary>
        private readonly ConcurrentDictionary<Type, Func<object, BsonValue>> _customSerializer = new ConcurrentDictionary<Type, Func<object, BsonValue>>();

        private readonly ConcurrentDictionary<Type, Func<BsonValue, object>> _customDeserializer = new ConcurrentDictionary<Type, Func<BsonValue, object>>();

        /// <summary>
        /// Type instantiator function to support IoC
        /// </summary>
        private readonly Func<Type, object> _typeInstantiator;

        /// <summary>
        /// Type name binder to control how type names are serialized to BSON documents
        /// </summary>
        private readonly ITypeNameBinder _typeNameBinder;

        private Func<string, string> _configuredFieldNameResolver;

        private Func<string, IEnumerable<string>> _configuredLegacyFieldNames;
        private Func<string, IEnumerable<string>> _resolveLegacyFieldNames;
        private readonly ConcurrentDictionary<string, string[]> _legacyFieldNamesCache =
            new ConcurrentDictionary<string, string[]>();

        /// <summary>
        /// Global mapper whose configuration is cloned when no mapper is supplied to LiteDatabase.
        /// </summary>
        public static BsonMapper Global = new BsonMapper();

        /// <summary>
        /// A resolver name for field
        /// </summary>
        public Func<string, string> ResolveFieldName;

        /// <summary>
        /// Provides alternate field names to try when deserializing legacy documents.
        /// Set this when using a custom field-name resolver.
        /// </summary>
        public Func<string, IEnumerable<string>> ResolveLegacyFieldNames
        {
            get => _resolveLegacyFieldNames;
            set
            {
                _resolveLegacyFieldNames = value;
                _legacyFieldNamesCache.Clear();
            }
        }

        /// <summary>
        /// Indicate that mapper do not serialize null values (default false)
        /// </summary>
        public bool SerializeNullValues { get; set; }

        /// <summary>
        /// Apply .Trim() in strings when serialize (default true)
        /// </summary>
        public bool TrimWhitespace { get; set; }

        /// <summary>
        /// Convert EmptyString to Null (default true)
        /// </summary>
        public bool EmptyStringToNull { get; set; }

        /// <summary>
        /// Get/Set if enum must be converted into Integer value. If false, enum will be converted into String value.
        /// MUST BE "true" to support LINQ expressions (default false)
        /// </summary>
        public bool EnumAsInteger { get; set; }

        /// <summary>
        /// Get/Set that mapper must include fields (default: false)
        /// </summary>
        public bool IncludeFields { get; set; }

        /// <summary>
        /// Get/Set that mapper must include non public (private, protected and internal) (default: false)
        /// </summary>
        public bool IncludeNonPublic { get; set; }

        /// <summary>
        /// Get/Set maximum depth for nested object (default 20)
        /// </summary>
        public int MaxDepth { get; set; }

        /// <summary>
        /// A custom callback to change MemberInfo behavior when converting to MemberMapper.
        /// Use mapper.ResolveMember(Type entity, MemberInfo property, MemberMapper documentMappedField)
        /// Set FieldName to null if you want remove from mapped document
        /// </summary>
        public Action<Type, MemberInfo, MemberMapper> ResolveMember;

        /// <summary>
        /// Custom resolve name collection based on Type 
        /// </summary>
        public Func<Type, string> ResolveCollectionName;

        #endregion

        public BsonMapper(Func<Type, object> customTypeInstantiator = null, ITypeNameBinder typeNameBinder = null)
        {
            this.SerializeNullValues = false;
            this.TrimWhitespace = true;
            this.EmptyStringToNull = true;
            this.EnumAsInteger = false;
            this.ResolveFieldName = (s) => s;
            this.ResolveMember = (t, mi, mm) => { };
            this.ResolveCollectionName = (t) => Reflection.IsEnumerable(t) ? Reflection.GetListItemType(t).Name : t.Name;
            this.IncludeFields = false;
            this.MaxDepth = 20;

            _typeInstantiator = customTypeInstantiator ?? ((Type t) => null);
            _typeNameBinder = typeNameBinder ?? DefaultTypeNameBinder.Instance;

            #region Register CustomTypes

            RegisterType<Uri>(uri => uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.ToString(), bson => new Uri(bson.AsString, UriKind.RelativeOrAbsolute));
            RegisterType<DateTimeOffset>(value => new BsonValue(value.UtcDateTime), bson => bson.AsDateTime.ToUniversalTime());
            RegisterType<TimeSpan>(value => new BsonValue(value.Ticks), bson => new TimeSpan(bson.AsInt64));
            RegisterType<Regex>(
                r => r.Options == RegexOptions.None ? new BsonValue(r.ToString()) : new BsonDocument { { "p", r.ToString() }, { "o", (int)r.Options } },
                value => value.IsString ? new Regex(value) : new Regex(value.AsDocument["p"].AsString, (RegexOptions)value.AsDocument["o"].AsInt32)
            );


            #endregion

        }

        #region Register CustomType

        /// <summary>
        /// Register a custom type serializer/deserialize function
        /// </summary>
        public void RegisterType<T>(Func<T, BsonValue> serialize, Func<BsonValue, T> deserialize)
        {
            _customSerializer[typeof(T)] = (o) => serialize((T)o);
            _customDeserializer[typeof(T)] = (b) => (T)deserialize(b);
        }

        /// <summary>
        /// Register a custom type serializer/deserialize function
        /// </summary>
        public void RegisterType(Type type, Func<object, BsonValue> serialize, Func<BsonValue, object> deserialize)
        {
            _customSerializer[type] = (o) => serialize(o);
            _customDeserializer[type] = (b) => deserialize(b);
        }

        #endregion

        /// <summary>
        /// Map your entity class to BsonDocument using fluent API
        /// </summary>
        public EntityBuilder<T> Entity<T>()
        {
            return new EntityBuilder<T>(this, _typeNameBinder);
        }

        #region LINQ expression translation

        private readonly LinqExpressionCache _linqExpressionCache = new LinqExpressionCache();
        internal int LinqExpressionCacheCount => _linqExpressionCache.Count;

        /// <summary>
        /// Resolve LINQ expression into BsonExpression
        /// </summary>
        public BsonExpression GetExpression<T, K>(Expression<Func<T, K>> predicate)
        {
            var expr = _linqExpressionCache.Resolve(this, predicate, typeof(K) == typeof(bool));

            LOG($"`{predicate.ToString()}` -> `{expr.Source}`", "LINQ");

            return expr;
        }

        /// <summary>
        /// Resolve LINQ expression into BsonExpression (for index only)
        /// </summary>
        public BsonExpression GetIndexExpression<T, K>(Expression<Func<T, K>> predicate)
        {
            var expr = _linqExpressionCache.Resolve(this, predicate, false);

            LOG($"`{predicate.ToString()}` -> `{expr.Source}`", "LINQ");

            return expr;
        }

        #endregion

        #region Predefinded Property Resolvers

        /// <summary>
        /// Use lower camel case resolution for convert property names to field names
        /// </summary>
        public BsonMapper UseCamelCase()
        {
            var resolver = new Func<string, string>(s => char.ToLowerInvariant(s[0]) + s.Substring(1));

            this.ResolveFieldName = resolver;
            _configuredFieldNameResolver = resolver;
            this.ResolveLegacyFieldNames = CreateLegacyCamelCaseFieldNames();
            _configuredLegacyFieldNames = this.ResolveLegacyFieldNames;

            return this;
        }

        private readonly Regex _lowerCaseDelimiter = new Regex("(?!(^[A-Z]))([A-Z])", RegexOptions.Compiled);

        /// <summary>
        /// Uses lower camel case with delimiter to convert property names to field names
        /// </summary>
        public BsonMapper UseLowerCaseDelimiter(char delimiter = '_')
        {
            var resolver = new Func<string, string>(s => _lowerCaseDelimiter.Replace(s, delimiter + "$2").ToLowerInvariant());

            this.ResolveFieldName = resolver;
            _configuredFieldNameResolver = resolver;
            this.ResolveLegacyFieldNames = CreateLegacyDelimitedFieldNames(delimiter);
            _configuredLegacyFieldNames = this.ResolveLegacyFieldNames;

            return this;
        }

        /// <summary>
        /// Uses the Turkish-culture field names written by older LiteDB versions with lower camel case.
        /// Use this to keep an existing database's field names until it has been migrated.
        /// </summary>
        public BsonMapper UseLegacyTurkishCamelCase()
        {
            var resolver = new Func<string, string>(s => ToLegacyTurkishLower(s[0]) + s.Substring(1));

            this.ResolveFieldName = resolver;
            _configuredFieldNameResolver = resolver;
            this.ResolveLegacyFieldNames = null;
            _configuredLegacyFieldNames = null;

            return this;
        }

        /// <summary>
        /// Uses the Turkish-culture field names written by older LiteDB versions with lower-case delimiters.
        /// Use this to keep an existing database's field names until it has been migrated.
        /// </summary>
        public BsonMapper UseLegacyTurkishLowerCaseDelimiter(char delimiter = '_')
        {
            var resolver = new Func<string, string>(s =>
                ToLegacyTurkishLower(_lowerCaseDelimiter.Replace(s, delimiter + "$2")));

            this.ResolveFieldName = resolver;
            _configuredFieldNameResolver = resolver;
            this.ResolveLegacyFieldNames = null;
            _configuredLegacyFieldNames = null;

            return this;
        }

        private static Func<string, IEnumerable<string>> CreateLegacyCamelCaseFieldNames()
        {
            return name => new[] { ToLegacyTurkishLower(name[0]) + name.Substring(1) };
        }

        private Func<string, IEnumerable<string>> CreateLegacyDelimitedFieldNames(char delimiter)
        {
            var lowerCaseDelimiter = _lowerCaseDelimiter;
            return name => new[] { ToLegacyTurkishLower(lowerCaseDelimiter.Replace(name, delimiter + "$2")) };
        }

        private static string ToLegacyTurkishLower(string value)
        {
            var chars = value.ToCharArray();

            for (var i = 0; i < chars.Length; i++)
            {
                chars[i] = ToLegacyTurkishLower(chars[i]);
            }

            return new string(chars);
        }

        private static char ToLegacyTurkishLower(char value)
        {
            if (value == 'I') return '\u0131';
            if (value == '\u0130') return 'i';
            return char.ToLowerInvariant(value);
        }

        internal IEnumerable<string> GetLegacyFieldNames(string memberName)
        {
            if (!HasLegacyFieldNameResolver) return Array.Empty<string>();

            return _legacyFieldNamesCache.GetOrAdd(memberName, name =>
                this.ResolveLegacyFieldNames(name)?.ToArray() ?? Array.Empty<string>());
        }

        internal bool HasLegacyFieldNameResolver =>
            this.ResolveLegacyFieldNames != null &&
            (this.ResolveFieldName == _configuredFieldNameResolver ||
                this.ResolveLegacyFieldNames != _configuredLegacyFieldNames);

        internal static bool IsLegacyFieldNameOwned(EntityMapper entity, MemberMapper member, string fieldName)
        {
            foreach (var other in entity.Members)
            {
                if (other != member && StringComparer.OrdinalIgnoreCase.Equals(other.FieldName, fieldName))
                {
                    return true;
                }
            }

            return false;
        }

        #endregion

        #region Register DbRef

        /// <summary>
        /// Register a property mapper as DbRef to serialize/deserialize only document reference _id
        /// </summary>
        internal static void RegisterDbRef(BsonMapper mapper, MemberMapper member, ITypeNameBinder typeNameBinder, string collection)
        {
            member.DbRefCollectionName = collection;

            if (member.IsEnumerable)
            {
                RegisterDbRefList(mapper, member, typeNameBinder);
            }
            else
            {
                RegisterDbRefItem(mapper, member, typeNameBinder);
            }
        }

        /// <summary>
        /// Register a property as a DbRef - implement a custom Serialize/Deserialize actions to convert entity to $id, $ref only
        /// </summary>
        private static void RegisterDbRefItem(BsonMapper mapper, MemberMapper member, ITypeNameBinder typeNameBinder)
        {
            // get entity
            var entity = mapper.GetEntityMapper(member.DataType);
            
            member.Serialize = (obj, m) =>
            {
                // supports null values when "SerializeNullValues = true"
                if (obj == null) return BsonValue.Null;
                entity.WaitForInitialization();
                
                var idField = entity.Id;

                // #768 if using DbRef with interface with no ID mapped
                if (idField == null) throw new LiteException(0, "There is no _id field mapped in your type: " + member.DataType.FullName);

                var id = idField.Getter(obj);

                var bsonDocument = new BsonDocument
                {
                    ["$id"] = m.Serialize(id.GetType(), id, 0),
                    ["$ref"] = member.DbRefCollectionName
                };

                if (member.DataType != obj.GetType())
                {
                    bsonDocument["$type"] = mapper.SerializeTypeName(obj.GetType());
                }

                return bsonDocument;
            };

            member.Deserialize = (bson, m) =>
            {
                // if not a document (maybe BsonValue.null) returns null
                if (bson == null || bson.IsDocument == false) return null;

                var doc = bson.AsDocument;
                var idRef = doc["$id"];
                var missing = doc["$missing"] == true;
                var included = doc.ContainsKey("$ref") == false;

                if (missing) return null;

                if (included)
                {
                    doc["_id"] = idRef;
                    if (doc.ContainsKey("$type"))
                    {
                        doc["_type"] = bson["$type"];
                    }

                    return m.Deserialize(entity.ForType, doc);

                }
                else
                {
                    return m.Deserialize(entity.ForType,
                        doc.ContainsKey("$type") ?
                            new BsonDocument { ["_id"] = idRef, ["_type"] = bson["$type"] } :
                            new BsonDocument { ["_id"] = idRef }); // if has $id, deserialize object using only _id object
                }

            };
        }

        /// <summary>
        /// Register a property as a DbRefList - implement a custom Serialize/Deserialize actions to convert entity to $id, $ref only
        /// </summary>
        private static void RegisterDbRefList(BsonMapper mapper, MemberMapper member, ITypeNameBinder typeNameBinder)
        {
            // get entity from list item type
            var entity = mapper.GetEntityMapper(member.UnderlyingType);

            member.Serialize = (list, m) =>
            {
                // supports null values when "SerializeNullValues = true"
                if (list == null) return BsonValue.Null;
                entity.WaitForInitialization();
                
                var result = new BsonArray();
                var idField = entity.Id;

                foreach (var item in (IEnumerable)list)
                {
                    if (item == null) continue;
                    if (idField == null) throw new LiteException(0, "There is no _id field mapped in your type: " + member.UnderlyingType.FullName);

                    var id = idField.Getter(item);

                    var bsonDocument = new BsonDocument
                    {
                        ["$id"] = m.Serialize(id.GetType(), id, 0),
                        ["$ref"] = member.DbRefCollectionName
                    };

                    if (member.UnderlyingType != item.GetType())
                    {
                        bsonDocument["$type"] = mapper.SerializeTypeName(item.GetType());
                    }

                    result.Add(bsonDocument);
                }

                return result;
            };

            member.Deserialize = (bson, m) =>
            {
                if (bson.IsArray == false) return null;

                var array = bson.AsArray;

                if (array.Count == 0) return m.Deserialize(member.DataType, array);

                // copy array changing $id to _id
                var result = new BsonArray();

                foreach (var item in array)
                {
                    if (item.IsDocument == false) continue;

                    var doc = item.AsDocument;
                    var idRef = doc["$id"];
                    var missing = doc["$missing"] == true;
                    var included = doc.ContainsKey("$ref") == false;

                    // if referece document are missing, do not inlcude on output list
                    if (missing) continue;

                    // if refId is null was included by "include" query, so "item" is full filled document
                    if (included)
                    {
                        item["_id"] = idRef;
                        if (item.AsDocument.ContainsKey("$type"))
                        {
                            item["_type"] = item["$type"];
                        }

                        result.Add(item);
                    }
                    else
                    {
                        var bsonDocument = new BsonDocument { ["_id"] = idRef };

                        if (item.AsDocument.ContainsKey("$type"))
                        {
                            bsonDocument["_type"] = item["$type"];
                        }

                        result.Add(bsonDocument);
                    }

                }

                return m.Deserialize(member.DataType, result);
            };
        }

        #endregion
    }
}
