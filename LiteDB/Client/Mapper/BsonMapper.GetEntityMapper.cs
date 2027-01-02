using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace LiteDB;

public partial class BsonMapper
{
    /// <summary>
    /// Mapping cache between Class/BsonDocument
    /// </summary>
    private readonly ConcurrentDictionary<Type, EntityMapper> _entities = new();
    private readonly ConcurrentDictionary<Type, EntityMapper> _generatedEntities = new();

    /// <summary>
    /// Registers an entity mapper emitted by the LiteDB source generator.
    /// </summary>
    /// <param name="mapper">The complete generated entity mapper.</param>
    /// <returns>The registered mapper.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="mapper"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Thrown when a mapper is already registered for the entity type.</exception>
    public EntityMapper RegisterGeneratedEntityMapper(EntityMapper mapper)
    {
        if (mapper == null) throw new ArgumentNullException(nameof(mapper));
        // The source generator registers here the mapper it emitted for a [BsonSourceGenerated] type.
        Utils.Reachability.Sometimes("api:BsonSourceGeneratedAttribute");

        if (_generatedEntities.TryAdd(mapper.ForType, mapper) == false)
        {
            throw new InvalidOperationException($"A source-generated entity mapper is already registered for '{mapper.ForType.FullName}'.");
        }

        foreach (var member in mapper.Members)
        {
            member.DefaultSetter = member.Setter;
        }

        // Generated metadata belongs exclusively to GetGeneratedCollection<T>.
        // Populating the ordinary mapper cache here made GetCollection<T> depend on
        // whether generated registration happened first and bypassed ordinary mapper
        // configuration such as ResolveFieldName.
        return mapper;
    }

    internal bool HasGeneratedEntityMapper(Type type)
    {
        return _generatedEntities.ContainsKey(type);
    }

    /// <summary>
    /// Get property mapper between typed .NET class and BsonDocument - Cache results
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
    internal EntityMapper GetEntityMapper(Type type)
    {
        if (_entities.TryGetValue(type, out EntityMapper mapper))
        {
            return mapper;
        }

        var cts = new CancellationTokenSource();
        var published = false;
        try
        {
            // We need to add the empty shell, because ``BuildEntityMapper`` may use this method recursively
            var newMapper = new EntityMapper(type, cts.Token);
            mapper = _entities.GetOrAdd(type, newMapper);
            if (ReferenceEquals(mapper, newMapper))
            {
                published = true;
                Exception failure = null;
                try
                {
                    this.BuildEntityMapper(mapper);
                    mapper.IsInitialized = true;
                    published = true;
                }
                catch (Exception ex)
                {
                    _entities.TryRemove(type, out _);
                    failure = ex;
                }

                // not in the catch block, see MemberFailure
                if (failure != null)
                {
                    throw new LiteException(LiteException.MAPPING_ERROR, failure,
                        "Error in '{0}' mapping: {1}", type.FullName, failure.Message);
                }
            }
        }
        finally
        {
            // Allow the Mapper to be used for de-/serialization
            cts.Cancel();
            // A published mapper retains this token. Disposing its source can race
            // with another caller acquiring the token's wait handle.
            if (!published) cts.Dispose();
        }

        return mapper;
    }

    /// <summary>
    /// Use this method to override how your class can be, by default, mapped from entity to Bson document.
    /// Returns an EntityMapper from each requested Type
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
    protected void BuildEntityMapper(EntityMapper mapper)
    {
        var attributeMappings = this.GetAttributeMappings();

        var members = this.GetTypeMembers(mapper.ForType);
        var id = this.GetIdMember(members);
        mapper.UsesCustomIdSelection = HasCustomIdSelection(GetType());

        foreach (var memberInfo in members)
        {
            // checks [BsonIgnore] and registered ignore attributes
            if (CustomAttributeExtensions.IsDefined(memberInfo, _bsonIgnoreAttribute, true) ||
                HasRegisteredAttribute(memberInfo, attributeMappings.IgnoreTypes, attributeMappings.IgnoreNames))
            {
                continue;
            }

            var name = this.ResolveFieldName(memberInfo.Name);

            // check if property has [BsonField]
            var field = (BsonFieldAttribute)CustomAttributeExtensions.GetCustomAttributes(memberInfo, _bsonFieldAttribute, true)
                .FirstOrDefault();

            // check if property has [BsonField] with a custom field name
            if (field?.Name != null)
            {
                name = field.Name;
            }

            // checks if memberInfo is id field
            if (memberInfo == id)
            {
                name = "_id";
            }

            // create getter/setter function
            var getter = Reflection.CreateGenericGetter(mapper.ForType, memberInfo);
            var setter = Reflection.CreateGenericSetter(mapper.ForType, memberInfo);

            // check if property has [BsonId] to get with was setted AutoId = true
            var autoId = (BsonIdAttribute)CustomAttributeExtensions.GetCustomAttributes(memberInfo, _bsonIdAttribute, true)
                .FirstOrDefault();
            var hasRegisteredId = autoId == null &&
                HasRegisteredAttribute(memberInfo, attributeMappings.IdTypes, attributeMappings.IdNames);

            var dataType = memberInfo is PropertyInfo
                ? (memberInfo as PropertyInfo).PropertyType
                : (memberInfo as FieldInfo).FieldType;

            var isEnumerable = Reflection.IsEnumerable(dataType);

            var member = new MemberMapper
            {
                AutoId = autoId == null ? !hasRegisteredId : autoId.AutoId,
                FieldName = name,
                HasExplicitFieldName = autoId != null || (memberInfo == id && hasRegisteredId) || field?.Name != null,
                ReflectedMember = memberInfo,
                MemberName = memberInfo.Name,
                DataType = dataType,
                IsEnumerable = isEnumerable,
                UnderlyingType = isEnumerable ? Reflection.GetListItemType(dataType) : dataType,
                Getter = getter,
                Setter = setter,
                DefaultSetter = setter
            };

            // check if property has [BsonRef]
            var dbRef = (BsonRefAttribute)CustomAttributeExtensions.GetCustomAttributes(memberInfo, _bsonRefAttribute, false)
                .FirstOrDefault();

            if (dbRef != null && memberInfo is PropertyInfo)
            {
                BsonMapper.RegisterDbRef(this, member, _typeNameBinder,
                    dbRef.Collection ?? this.GetCollectionName((memberInfo as PropertyInfo).PropertyType));
            }

            // support callback to user modify member mapper
            this.ResolveMember?.Invoke(mapper.ForType, memberInfo, member);

            // test if has name and there is no duplicate field
            // when member is not ignore
            if (member.FieldName != null &&
                mapper.Members.Any(x => x.FieldName.Equals(name, StringComparison.OrdinalIgnoreCase)) == false &&
                !member.IsIgnore)
            {
                mapper.Members.Add(member);
            }
        }
    }

    /// <summary>
    /// Gets MemberInfo that refers to Id from a document object.
    /// </summary>
    protected virtual MemberInfo GetIdMember(IEnumerable<MemberInfo> members)
    {
        var attributeMappings = this.GetAttributeMappings();

        return IdMemberRule.Select(members,
            x => x.Name,
            x => x.ReflectedType.Name,
            x => x.DeclaringType.Name,
            x => CustomAttributeExtensions.IsDefined(x, _bsonIdAttribute, true),
            x => HasRegisteredAttribute(x, attributeMappings.IdTypes, attributeMappings.IdNames));
    }

    /// <summary>
    /// Returns all member that will be have mapper between POCO class to document
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
    protected virtual IEnumerable<MemberInfo> GetTypeMembers(Type type)
    {
        var members = new List<MemberInfo>();

        var flags = this.IncludeNonPublic
            ? (BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            : (BindingFlags.Public | BindingFlags.Instance);

        // Reflection does not include inherited interface properties. Visit the
        // most-derived contracts first so a redeclaration owns its member name.
        var contracts = type.IsInterface
            ? new[] { type }.Concat(type.GetInterfaces().OrderByDescending(x => x.GetInterfaces().Length)
                .ThenBy(x => x.FullName, StringComparer.Ordinal))
            : new[] { type };
        var properties = contracts.SelectMany(contract => contract.GetProperties(flags))
            .Where(x => x.CanRead && x.GetIndexParameters().Length == 0);
        if (type.IsInterface)
        {
            var declared = properties.Distinct().ToArray();
            properties = declared.Where(property => !declared.Any(other => other.Name == property.Name &&
                other.DeclaringType != property.DeclaringType &&
                other.DeclaringType.GetInterfaces().Contains(property.DeclaringType)));
        }
        members.AddRange(properties.Select(x => x as MemberInfo));

        var shouldIncludeFields = members.Count == 0
                                  && type.GetTypeInfo().IsValueType;

        if (shouldIncludeFields || this.IncludeFields)
        {
            members.AddRange(type.GetFields(flags).Where(x => !x.Name.EndsWith("k__BackingField") && x.IsStatic == false)
                .Select(x => x as MemberInfo));
        }

        return members;
    }

    /// <summary>
    /// Get best construtor to use to initialize this entity.
    /// - Look if contains [BsonCtor] attribute
    /// - Look for parameterless ctor
    /// - Look for first contructor with parameter and use BsonDocument to send RawValue
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
    protected virtual CreateObject GetTypeCtor(EntityMapper mapper)
    {
        Type type = mapper.ForType;
        List<CreateObject> Mappings = new List<CreateObject>();
        bool returnZeroParamNull = false;
        bool missingParameterNames = false;
        foreach (ConstructorInfo ctor in type.GetConstructors())
        {
            ParameterInfo[] pars = ctor.GetParameters();
            // For 0 parameters, we can let the Reflection.CreateInstance handle it, unless they've specified a [BsonCtor] attribute on a different constructor.
            if (pars.Length == 0)
            {
                returnZeroParamNull = true;
                continue;
            }

            var paramMap = new MemberMapper[pars.Length];
            if (pars.Any(parameter => string.IsNullOrEmpty(parameter.Name)))
            {
                if (ctor.GetCustomAttribute<BsonCtorAttribute>() != null)
                    throw MissingConstructorParameterNames(type);
                missingParameterNames = true;
                continue;
            }
            int i;
            for (i = 0; i < pars.Length; i++)
            {
                ParameterInfo par = pars[i];
                var mi = mapper.Members.FirstOrDefault(member => member.DataType == par.ParameterType &&
                    member.MemberName.Equals(par.Name, StringComparison.OrdinalIgnoreCase)) ??
                    mapper.Members.FirstOrDefault(member => member.DataType == par.ParameterType &&
                        member.FieldName.Equals(par.Name, StringComparison.OrdinalIgnoreCase));

                if (mi == null)
                {
                    break;
                }

                paramMap[i] = mi;
            }

            if (i < pars.Length)
            {
                continue;
            }

            CreateObject toAdd = new MappedConstructor(this, ctor, paramMap).Create;
            if (ctor.GetCustomAttribute<BsonCtorAttribute>() != null)
            {
                return toAdd;
            }
            else
            {
                Mappings.Add(toAdd);
            }
        }

        if (returnZeroParamNull)
        {
            return null;
        }

        if (Mappings.Count == 0 && missingParameterNames)
            throw MissingConstructorParameterNames(type);
        return Mappings.FirstOrDefault();
    }
}
