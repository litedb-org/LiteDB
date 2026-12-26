using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using LiteDB.SourceGenerator.Models;
using LiteDB.SourceGenerator.Utilities;

using Microsoft.CodeAnalysis;

namespace LiteDB.SourceGenerator.Analysis;

internal static class BsonModelAnalyzer
{
    private const string BsonIdAttributeName = "LiteDB.BsonIdAttribute";
    private const string BsonFieldAttributeName = "LiteDB.BsonFieldAttribute";
    private const string BsonIgnoreAttributeName = "LiteDB.BsonIgnoreAttribute";

    public static ModelDescriptor? TryDescribe(INamedTypeSymbol type, CancellationToken cancellationToken) =>
        Analyze(type, cancellationToken).Model;

    public static ModelAnalysisResult Analyze(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var typeName = SymbolNameFormatter.GetTypeName(type);

        if (type.TypeKind != TypeKind.Class || type.IsAbstract || type.IsGenericType || type.ContainingType is not null)
        {
            return ModelAnalysisResult.InvalidModel("it must be a non-abstract, non-generic, top-level class");
        }

        if (!type.IsSealed)
        {
            return ModelAnalysisResult.InvalidModel("it must be sealed because generated collections do not support derived runtime types");
        }

        if (type.DeclaredAccessibility is not Accessibility.Public and not Accessibility.Internal)
        {
            return ModelAnalysisResult.InvalidModel("it must be public or internal");
        }

        if (!type.InstanceConstructors.Any(static constructor =>
                constructor.Parameters.Length == 0 &&
                constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal))
        {
            return ModelAnalysisResult.InvalidModel("an accessible parameterless constructor is required");
        }

        var hierarchy = new List<INamedTypeSymbol>();
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (current.TypeKind != TypeKind.Class || current.IsGenericType || current.ContainingType is not null)
            {
                return ModelAnalysisResult.InvalidModel("all base classes must be non-generic, top-level classes");
            }

            if (current.DeclaredAccessibility is not Accessibility.Public and not Accessibility.Internal)
            {
                return ModelAnalysisResult.InvalidModel("all base classes must be public or internal");
            }

            hierarchy.Add(current);
        }

        hierarchy.Reverse();

        var properties = new List<PropertyDescriptor>();
        var memberNames = new HashSet<string>(StringComparer.Ordinal);
        var symbols = GetSelectedProperties(hierarchy, cancellationToken);
        var id = SelectId(symbols, hierarchy, type);
        var mapped = new List<IPropertySymbol>();
        foreach (var property in symbols)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (HasAttribute(property, BsonIgnoreAttributeName))
            {
                continue;
            }

            if (HasAttribute(property, "LiteDB.BsonRefAttribute"))
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' uses BsonRef, which generated mappings do not support");
            }

            if (property.IsStatic || property.IsIndexer)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' must be a non-static, non-indexed property");
            }

            var isId = SymbolEqualityComparer.Default.Equals(property, id);
            if (!isId && IsComputedProperty(property))
            {
                // The object holds a value that somebody set through the base class, so it is no computed one.
                if (OverridesSetter(property))
                {
                    return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' overrides a property with a setter but declares only a getter, so its value would not be stored; declare the setter too or mark it with BsonIgnore");
                }

                continue;
            }

            if (property.DeclaredAccessibility is not Accessibility.Public ||
                property.GetMethod is null || property.GetMethod.DeclaredAccessibility is not Accessibility.Public ||
                property.SetMethod is null || property.SetMethod.DeclaredAccessibility is not Accessibility.Public ||
                property.SetMethod.IsInitOnly)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' must have public non-init getter and setter accessors");
            }

            if (!memberNames.Add(property.Name))
            {
                return ModelAnalysisResult.MappingConflict($"multiple mapped properties are named '{property.Name}' across the inheritance hierarchy");
            }

            var kind = PropertyTypeAnalyzer.GetPropertyKind(property.Type);
            if (kind == PropertyKind.Unsupported)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' has an unsupported type '{property.Type.ToDisplayString()}'");
            }

            if (GetDerivedAttribute(property) is { } derivedAttribute)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' is marked with '{derivedAttribute}', a derived attribute whose values are not known when the code is compiled");
            }

            mapped.Add(property);
            var fieldName = isId ? "_id" : GetFieldName(property);
            var scalarKind = PropertyTypeAnalyzer.GetScalarConversionKind(property.Type, out var isNullableScalar);
            properties.Add(new PropertyDescriptor(
                Name: property.Name,
                Identifier: SymbolNameFormatter.EscapeIdentifier(property.Name),
                TypeName: SymbolNameFormatter.GetTypeName(property.Type),
                FieldName: fieldName,
                Kind: kind,
                ScalarKind: scalarKind,
                EnumUnderlyingKind: PropertyTypeAnalyzer.GetEnumUnderlyingConversionKind(property.Type),
                ScalarTypeName: GetScalarTypeName(property.Type),
                IsNullableScalar: isNullableScalar,
                AutoId: GetAutoId(GetAttribute(property, BsonIdAttributeName)),
                // Like EntityMapper.Id, which also finds a property that is only stored as "_id".
                IsId: fieldName == "_id"));
        }

        foreach (var property in mapped)
        {
            // In generated code the name means the hiding member. The runtime mapper can store the hidden property.
            var hiding = hierarchy.SkipWhile(level => !SymbolEqualityComparer.Default.Equals(level, property.ContainingType)).Skip(1)
                .FirstOrDefault(level => !level.GetMembers(property.Name).IsEmpty);
            if (hiding is not null)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' of '{property.ContainingType.Name}' is hidden by a member of '{hiding.Name}'; mark it with BsonIgnore or rename one of the two");
            }
        }

        if (properties.Count == 0)
        {
            return ModelAnalysisResult.InvalidModel("at least one supported property is required");
        }

        if (mapped.Count(static property => HasAttribute(property, BsonIdAttributeName)) > 1)
        {
            return ModelAnalysisResult.MappingConflict("multiple properties are marked with BsonId");
        }

        var fieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties)
        {
            if (!fieldNames.Add(property.FieldName))
            {
                return ModelAnalysisResult.MappingConflict($"multiple mapped properties use BSON field name '{property.FieldName}' across the inheritance hierarchy");
            }
        }

        return ModelAnalysisResult.Supported(new ModelDescriptor(
            typeName,
            new EquatableArray<PropertyDescriptor>(properties)));
    }

    private static IReadOnlyList<IPropertySymbol> GetSelectedProperties(
        IReadOnlyList<INamedTypeSymbol> hierarchy,
        CancellationToken cancellationToken)
    {
        var overriddenAncestors = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        foreach (var level in hierarchy)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var property in level.GetMembers().OfType<IPropertySymbol>())
            {
                for (var overridden = property.OverriddenProperty; overridden is not null; overridden = overridden.OverriddenProperty)
                {
                    overriddenAncestors.Add(overridden);
                }
            }
        }

        var selected = new List<IPropertySymbol>();
        foreach (var level in hierarchy)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var property in level.GetMembers().OfType<IPropertySymbol>().OrderBy(static property => property.Locations.FirstOrDefault()?.SourceSpan.Start ?? int.MaxValue))
            {
                if (property.IsImplicitlyDeclared == false && overriddenAncestors.Contains(property) == false)
                {
                    selected.Add(property);
                }
            }
        }

        return selected;
    }

    /// <summary>
    /// The ID that BsonMapper.GetIdMember selects from the readable properties, of the class before those of its bases.
    /// It can be an ignored one, and then the class has no ID.
    /// </summary>
    private static IPropertySymbol? SelectId(IReadOnlyList<IPropertySymbol> properties, List<INamedTypeSymbol> hierarchy, INamedTypeSymbol type) => IdMemberRule.Select(
        properties.Where(static property => !property.IsStatic && !property.IsIndexer && property.GetMethod is not null &&
            property.DeclaredAccessibility == Accessibility.Public)
            .OrderByDescending(property => hierarchy.IndexOf(property.ContainingType))
            // Reflection does not return a property that is hidden by another one of the same type.
            .GroupBy(static property => property.Name + " " + SymbolNameFormatter.GetTypeName(property.Type)).Select(static group => group.First()),
        static property => property.Name,
        _ => type.Name,
        static property => property.ContainingType.Name,
        static property => HasAttribute(property, BsonIdAttributeName));

    private static string GetFieldName(IPropertySymbol property)
    {
        var fieldAttribute = GetAttribute(property, BsonFieldAttributeName);
        if (fieldAttribute is not null)
        {
            if (fieldAttribute.ConstructorArguments.Length > 0 &&
                fieldAttribute.ConstructorArguments[0].Value is string constructorName &&
                !string.IsNullOrEmpty(constructorName))
            {
                return constructorName;
            }

            foreach (var namedArgument in fieldAttribute.NamedArguments)
            {
                if (namedArgument.Key == "Name" &&
                    namedArgument.Value.Value is string namedName &&
                    !string.IsNullOrEmpty(namedName))
                {
                    return namedName;
                }
            }
        }

        return property.Name;
    }

    private static bool IsComputedProperty(IPropertySymbol property)
    {
        if (property.GetMethod?.DeclaredAccessibility != Accessibility.Public || property.SetMethod is not null)
        {
            return false;
        }

        return !HasAttribute(property, BsonIdAttributeName) && !HasAttribute(property, BsonFieldAttributeName);
    }

    private static bool OverridesSetter(IPropertySymbol property)
    {
        while (property.OverriddenProperty is { } overridden)
        {
            if (overridden.SetMethod is not null) return true;
            property = overridden;
        }

        return false;
    }

    /// <summary>The name of an attribute that gives a value for the mapping but does not have it in its arguments.</summary>
    private static string? GetDerivedAttribute(IPropertySymbol property)
    {
        return new[] { BsonIdAttributeName, BsonFieldAttributeName }
            .Select(name => (Expected: name, GetAttribute(property, name)?.AttributeClass))
            .FirstOrDefault(static found => found.AttributeClass is { } type && type.ToDisplayString() != found.Expected).AttributeClass?.Name;
    }

    private static bool GetAutoId(AttributeData? attribute)
    {
        return attribute?.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not bool autoId
            || autoId;
    }

    private static AttributeData? GetAttribute(IPropertySymbol property, string metadataName)
    {
        for (var current = property; current is not null; current = current.OverriddenProperty)
        {
            var attribute = current.GetAttributes().FirstOrDefault(candidate =>
                IsOrDerivesFrom(candidate.AttributeClass, metadataName));
            if (attribute is not null)
            {
                return attribute;
            }
        }

        return null;
    }

    /// <summary>The runtime mapper takes an attribute of a derived class for the one it derives from.</summary>
    private static bool IsOrDerivesFrom(INamedTypeSymbol? type, string metadataName)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (string.Equals(type.ToDisplayString(), metadataName, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private static bool HasAttribute(IPropertySymbol property, string metadataName)
    {
        return GetAttribute(property, metadataName) is not null;
    }

    private static string GetScalarTypeName(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullableType)
        {
            type = nullableType.TypeArguments[0];
        }

        return SymbolNameFormatter.GetTypeName(type);
    }
}
