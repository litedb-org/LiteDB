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
    public static ModelDescriptor? TryDescribe(INamedTypeSymbol type, Compilation compilation, CancellationToken cancellationToken) =>
        Analyze(type, compilation, cancellationToken).Model;

    public static ModelAnalysisResult Analyze(INamedTypeSymbol type, Compilation compilation, CancellationToken cancellationToken)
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

        var values = new ValueAnalyzer(compilation, cancellationToken);
        if (values.Uses.GetUseError(type) is { } typeError)
        {
            return ModelAnalysisResult.InvalidModel(typeError);
        }

        var mappingError = default(string);
        var properties = new List<PropertyDescriptor>();
        var memberNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in GetSelectedProperties(hierarchy, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (MappingAttributes.Has(property, MappingAttributes.BsonIgnore) || values.Uses.IsPrivateElsewhere(property))
            {
                continue;
            }

            if (MappingAttributes.Has(property, MappingAttributes.BsonRef))
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' uses BsonRef, which generated mappings do not support");
            }

            if (property.IsStatic || property.IsIndexer)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' must be a non-static, non-indexed property");
            }

            if (IsComputedProperty(property))
            {
                if (values.Uses.GetHiddenAccessorError(property) is { } accessorError)
                {
                    return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' {accessorError}");
                }

                continue;
            }

            if (property.DeclaredAccessibility is not Accessibility.Public ||
                property.GetMethod is null || property.GetMethod.DeclaredAccessibility is not Accessibility.Public ||
                property.SetMethod is null || property.SetMethod.DeclaredAccessibility is not Accessibility.Public ||
                property.SetMethod.IsInitOnly)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' must have public non-init getter and setter accessors{MemberUseAnalyzer.GetOrigin(property, type)}");
            }

            if (!memberNames.Add(property.Name))
            {
                return ModelAnalysisResult.MappingConflict($"multiple mapped properties are named '{property.Name}' across the inheritance hierarchy");
            }

            if (values.Uses.GetUseError(property) is { } useError)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' cannot be used: {useError}");
            }

            mappingError ??= values.Uses.GetMappingError(property, type) is { } error ? $"property '{property.Name}' {error}" : null;
            if (values.Describe(property.Type, isItem: false, out var reason) is not { } value)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' has an unsupported type '{property.Type.ToDisplayString()}': {reason}");
            }

            properties.Add(CreateProperty(property, value));
        }

        if (mappingError is not null)
        {
            return ModelAnalysisResult.InvalidProperty(mappingError);
        }

        if (properties.Count == 0)
        {
            return ModelAnalysisResult.InvalidModel("at least one supported property is required");
        }

        if (!TrySelectId(properties, out var id, out var conflict))
        {
            return ModelAnalysisResult.MappingConflict(conflict!);
        }

        if (id is { Value: { IsCollection: true } or { Kind: PropertyKind.Entity } })
        {
            return ModelAnalysisResult.InvalidProperty($"property '{id.Name}' is the ID and must be a scalar");
        }

        if (id is not null)
        {
            for (var index = 0; index < properties.Count; index++)
            {
                if (string.Equals(properties[index].Name, id.Name, StringComparison.Ordinal))
                {
                    properties[index] = properties[index] with { FieldName = "_id", IsId = true };
                    break;
                }
            }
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
            new EquatableArray<PropertyDescriptor>(properties),
            values.GetNestedModels(),
            Warnings: new EquatableArray<string>(values.Uses.Warnings)));
    }

    public static PropertyDescriptor CreateProperty(IPropertySymbol property, ValueDescriptor value) => new(
        Name: property.Name,
        Identifier: SymbolNameFormatter.EscapeIdentifier(property.Name),
        FieldName: MappingAttributes.GetFieldName(property),
        Value: value,
        HasBsonId: MappingAttributes.Has(property, MappingAttributes.BsonId),
        IsDeclaringTypeId: string.Equals(property.Name, property.ContainingType.Name + "Id", StringComparison.OrdinalIgnoreCase),
        AutoId: MappingAttributes.GetAutoId(property),
        IsId: false,
        HasSetter: property.SetMethod is not null);

    /// <summary>Select the ID of an annotated type, if it has one. False for a conflict.</summary>
    public static bool TrySelectId(IReadOnlyList<PropertyDescriptor> properties, out PropertyDescriptor? id, out string? conflict)
    {
        id = null;
        conflict = null;
        var explicitIds = properties.Where(static property => property.HasBsonId).ToArray();
        if (explicitIds.Length > 1)
        {
            conflict = "multiple properties are marked with BsonId";
            return false;
        }

        if (explicitIds.Length == 1)
        {
            id = explicitIds[0];
        }
        else
        {
            // Match BsonMapper.GetIdMember: Id wins over <DeclaringTypeName>Id, including inherited members.
            var conventionalIds = properties.Where(static property =>
                string.Equals(property.Name, "Id", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (conventionalIds.Length == 0)
            {
                conventionalIds = properties.Where(static property => property.IsDeclaringTypeId).ToArray();
            }

            if (conventionalIds.Length > 1)
            {
                conflict = "multiple properties match generated ID conventions across the inheritance hierarchy";
                return false;
            }

            if (conventionalIds.Length == 1)
            {
                id = conventionalIds[0];
            }
        }

        return true;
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

    private static bool IsComputedProperty(IPropertySymbol property)
    {
        if (property.GetMethod?.DeclaredAccessibility != Accessibility.Public || property.SetMethod is not null)
        {
            return false;
        }

        if (MappingAttributes.Has(property, MappingAttributes.BsonId) || MappingAttributes.Has(property, MappingAttributes.BsonField))
        {
            return false;
        }

        return !string.Equals(property.Name, "Id", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(property.Name, property.ContainingType.Name + "Id", StringComparison.OrdinalIgnoreCase);
    }
}
