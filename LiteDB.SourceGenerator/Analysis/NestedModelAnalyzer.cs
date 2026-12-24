using System;
using System.Collections.Generic;
using System.Linq;

using LiteDB.SourceGenerator.Models;
using LiteDB.SourceGenerator.Utilities;

using Microsoft.CodeAnalysis;

namespace LiteDB.SourceGenerator.Analysis;

/// <summary>
/// Describes a class that other entities hold. Unlike an annotated type, it follows BsonMapper.BuildEntityMapper in
/// every detail: the order of the members, getter-only properties, which are stored but not read, and the ID.
/// </summary>
internal sealed class NestedModelAnalyzer(ValueAnalyzer values)
{
    public ModelDescriptor? Describe(INamedTypeSymbol type, string typeName, out string? reason)
    {
        reason = GetTypeError(type) ?? GetGetterError(type);
        if (reason is not null)
        {
            return null;
        }

        var symbols = GetReadableProperties(type);
        var id = SelectId(symbols, type);
        symbols.RemoveAll(static property => MappingAttributes.Has(property, MappingAttributes.BsonIgnore));
        if (new ConstructorAnalyzer(type, symbols, id, values.Uses).Select(out var bound, out reason) is not { } constructor)
        {
            return null;
        }

        var properties = new List<PropertyDescriptor>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "_type" };
        foreach (var symbol in symbols)
        {
            reason = GetPropertyError(symbol, type);
            if (reason is not null)
            {
                return null;
            }

            if (values.Describe(symbol.Type, isItem: false, out reason) is not { } value)
            {
                reason = $"its property '{symbol.Name}' has an unsupported type '{symbol.Type.ToDisplayString()}': {reason}";
                return null;
            }

            var property = PropertyAnalyzer.Describe(symbol, value, bound, values.Uses);
            if (SymbolEqualityComparer.Default.Equals(symbol, id))
            {
                property = property with { FieldName = "_id", IsId = true };
            }

            if (!names.Add(property.Name) || !fields.Add(property.FieldName))
            {
                reason = $"its property '{symbol.Name}' has a name or BSON field name that another property has or that is reserved";
                return null;
            }

            properties.Add(property);
        }

        if (!properties.Any(static property => property.IsRead))
        {
            reason = "it has no public property with a setter or a constructor parameter, so nothing could be read back";
            return null;
        }

        foreach (var symbol in symbols)
        {
            var isBound = bound.Contains(symbol, SymbolEqualityComparer.Default);
            var setterError = PropertyAnalyzer.GetSetterError(symbol, isBound, values.Uses);
            if ((values.Uses.GetMappingError(symbol, type, isBound) ?? (setterError is null ? null : setterError + MemberUseAnalyzer.GetOrigin(symbol, type))) is { } error)
            {
                reason = $"its property '{symbol.Name}' {error}";
                return null;
            }
        }

        // Expressions use the field names of the annotated type for both.
        if (MappingAttributes.Has(type, BsonSourceGenerationMetadataNames.Attribute) &&
            BsonModelAnalyzer.TrySelectId(properties, out var annotatedId, out _) &&
            annotatedId?.Name != properties.FirstOrDefault(static property => property.IsId)?.Name)
        {
            reason = "it has another ID as a nested object than as an annotated type; mark the ID with BsonId";
            return null;
        }

        return new ModelDescriptor(typeName, new EquatableArray<PropertyDescriptor>(properties), constructor, IsSealed: type.IsSealed);
    }

    private string? GetTypeError(INamedTypeSymbol type)
    {
        if (type.AllInterfaces.Any(static implemented => implemented.SpecialType == SpecialType.System_Collections_IEnumerable))
        {
            return "of the collection types, only arrays, List<T>, HashSet<T>, Dictionary<string, T> and interfaces they are read into are supported";
        }

        if (values.Uses.GetUseError(type) is { } error)
        {
            return error;
        }

        if (type.TypeKind == TypeKind.Interface || type.IsAbstract || type.SpecialType == SpecialType.System_Object)
        {
            return "the type of the instance would have to be stored; declare the property with a concrete class";
        }

        if (type.TypeKind != TypeKind.Class || type.IsGenericType)
        {
            return type.TypeKind == TypeKind.Struct ? "structs are not supported" : "only non-generic classes are supported";
        }

        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            if (current.IsGenericType)
            {
                return $"its base class '{current.ToDisplayString()}' is generic";
            }

            if (current.ToDisplayString() == "LiteDB.BsonValue")
            {
                return "BSON values are supported in Dictionary<string, object> only";
            }

            if (!values.Uses.IsAccessible(current))
            {
                return $"'{current.ToDisplayString()}' must be public or internal";
            }
        }

        return null;
    }

    /// <summary>A property without a getter is not mapped, but in another assembly it can have one that is not visible.</summary>
    private string? GetGetterError(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.GetMethod is null && !property.IsStatic && !property.IsIndexer && property.DeclaredAccessibility == Accessibility.Public &&
                    !MappingAttributes.Has(property, MappingAttributes.BsonIgnore) && values.Uses.GetHiddenAccessorError(property, isBound: false) is { } error)
                {
                    return $"its property '{property.Name}' {error}";
                }
            }
        }

        return null;
    }

    /// <summary>The properties of Type.GetProperties that can be read, in its order: from the class to its bases.</summary>
    public static List<IPropertySymbol> GetReadableProperties(INamedTypeSymbol type)
    {
        var result = new List<IPropertySymbol>();
        var overridden = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
            {
                if (property.OverriddenProperty is { } ancestor)
                {
                    overridden.Add(ancestor);
                }

                if (!property.IsStatic && !property.IsIndexer && property.GetMethod is not null &&
                    property.DeclaredAccessibility == Accessibility.Public && !overridden.Contains(property))
                {
                    result.Add(property);
                }
            }
        }

        return result;
    }

    /// <summary>BsonMapper.GetIdMember, which also considers ignored properties.</summary>
    public static IPropertySymbol? SelectId(List<IPropertySymbol> properties, INamedTypeSymbol type)
    {
        return properties.Find(static property => MappingAttributes.Has(property, MappingAttributes.BsonId)) ??
            Find(static _ => "Id") ??
            Find(_ => type.Name + "Id") ??
            Find(static property => property.ContainingType.Name + "Id");

        IPropertySymbol? Find(Func<IPropertySymbol, string> name) =>
            properties.Find(property => string.Equals(property.Name, name(property), StringComparison.OrdinalIgnoreCase));
    }

    private string? GetPropertyError(IPropertySymbol property, INamedTypeSymbol type)
    {
        if (MappingAttributes.Has(property, MappingAttributes.BsonRef))
        {
            return $"its property '{property.Name}' uses BsonRef, which generated mappings do not support";
        }

        // A getter-only property is stored, like by the runtime mapper, and read back only by the constructor.
        return property.GetMethod!.DeclaredAccessibility != Accessibility.Public || property.ReturnsByRef || property.ReturnsByRefReadonly
            ? $"its property '{property.Name}' must have a public getter that does not return a reference{MemberUseAnalyzer.GetOrigin(property, type)}"
            : values.Uses.GetUseError(property) is { } error ? $"its property '{property.Name}' cannot be used: {error}" : null;
    }
}
