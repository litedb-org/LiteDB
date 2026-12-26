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

        var members = NestedModelAnalyzer.GetReadableProperties(type);
        var memberId = NestedModelAnalyzer.SelectId(members, type);
        members.RemoveAll(static property => MappingAttributes.Has(property, MappingAttributes.BsonIgnore));
        if (new ConstructorAnalyzer(type, members, memberId, values.Uses).Select(out var bound, out var constructorError) is not { } constructor)
        {
            return ModelAnalysisResult.InvalidModel(constructorError!);
        }

        var mappingError = default(string);
        var markedIds = 0;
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

            var isBound = bound.Contains(property, SymbolEqualityComparer.Default);
            var isId = SymbolEqualityComparer.Default.Equals(property, memberId);
            if (!isId && !isBound && IsComputedProperty(property))
            {
                if (values.Uses.GetHiddenAccessorError(property, isBound: false) is { } accessorError)
                {
                    return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' {accessorError}");
                }

                // The object holds a value that somebody set through the base class, so it is no computed one.
                if (OverridesSetter(property))
                {
                    return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' overrides a property with a setter but declares only a getter, so its value would not be stored; declare the setter too or mark it with BsonIgnore");
                }

                continue;
            }

            if (property.DeclaredAccessibility is not Accessibility.Public ||
                property.GetMethod is null || property.GetMethod.DeclaredAccessibility is not Accessibility.Public ||
                property.SetMethod is null && !isBound)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' must be public, with a public getter and with a setter or a constructor parameter of the same name and type{MemberUseAnalyzer.GetOrigin(property, type)}");
            }

            if (PropertyAnalyzer.GetSetterError(property, isBound, values.Uses) is { } setterError)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' {setterError}{MemberUseAnalyzer.GetOrigin(property, type)}");
            }

            if (!memberNames.Add(property.Name))
            {
                return ModelAnalysisResult.MappingConflict($"multiple mapped properties are named '{property.Name}' across the inheritance hierarchy");
            }

            if (values.Uses.GetUseError(property) is { } useError)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' cannot be used: {useError}");
            }

            mappingError ??= values.Uses.GetMappingError(property, type, isBound) is { } error ? $"property '{property.Name}' {error}" : null;
            if (values.Describe(property.Type, isItem: false, out var reason) is not { } value)
            {
                return ModelAnalysisResult.InvalidProperty($"property '{property.Name}' has an unsupported type '{property.Type.ToDisplayString()}': {reason}");
            }

            properties.Add(PropertyAnalyzer.Describe(property, value, bound, values.Uses, isId));
            markedIds += MappingAttributes.Has(property, MappingAttributes.BsonId) ? 1 : 0;
        }

        if (mappingError is not null)
        {
            return ModelAnalysisResult.InvalidProperty(mappingError);
        }

        if (properties.Count == 0)
        {
            return ModelAnalysisResult.InvalidModel("at least one supported property is required");
        }

        if (markedIds > 1)
        {
            return ModelAnalysisResult.MappingConflict("multiple properties are marked with BsonId");
        }

        if (properties.Find(static property => property.IsId) is { Value: { IsCollection: true } or { Kind: PropertyKind.Entity } } id)
        {
            return ModelAnalysisResult.InvalidProperty($"property '{id.Name}' is the ID and must be a scalar");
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
            constructor,
            values.GetNestedModels(),
            Warnings: new EquatableArray<string>(values.Uses.Warnings)));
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

        return !MappingAttributes.Has(property, MappingAttributes.BsonId) && !MappingAttributes.Has(property, MappingAttributes.BsonField);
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
}
