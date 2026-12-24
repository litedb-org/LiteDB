using System;
using System.Collections.Generic;
using System.Linq;

using LiteDB.SourceGenerator.Models;

using Microsoft.CodeAnalysis;

namespace LiteDB.SourceGenerator.Analysis;

/// <summary>Describes one mapped property and how a stored value gets into it.</summary>
internal static class PropertyAnalyzer
{
    public static PropertyDescriptor Describe(IPropertySymbol property, ValueDescriptor value, IReadOnlyList<IPropertySymbol> bound, MemberUseAnalyzer uses) => new(
        Name: property.Name,
        Identifier: SymbolNameFormatter.EscapeIdentifier(property.Name),
        FieldName: MappingAttributes.GetFieldName(property),
        Value: value,
        HasBsonId: MappingAttributes.Has(property, MappingAttributes.BsonId),
        IsDeclaringTypeId: string.Equals(property.Name, property.ContainingType.Name + "Id", StringComparison.OrdinalIgnoreCase),
        AutoId: MappingAttributes.GetAutoId(property),
        IsId: false,
        Setter: GetSetterKind(property, bound.Contains(property, SymbolEqualityComparer.Default), uses),
        DeclaringTypeName: SymbolNameFormatter.GetTypeName(property.ContainingType),
        IsBound: bound.Contains(property, SymbolEqualityComparer.Default));

    /// <summary>Why generated code cannot call the setter the runtime mapper calls, or null.</summary>
    public static string? GetSetterError(IPropertySymbol property, bool isBound, MemberUseAnalyzer uses)
    {
        if (ConstructorAnalyzer.HasUnsafeAccessor(property.ContainingType))
        {
            return null;
        }

        return GetSetterKind(property, isBound, uses) == SetterKind.Accessor ? "has an init-only, non-public or obsolete setter, which needs .NET 8 or later"
            : isBound && uses.HasHiddenSetter(property) == true
                ? $"has a non-public setter in '{property.ContainingAssembly.Name}', which needs .NET 8 or later: the runtime mapper calls it if the constructor changes the value"
                : null;
    }

    private static SetterKind GetSetterKind(IPropertySymbol property, bool isBound, MemberUseAnalyzer uses)
    {
        if (property.SetMethod is not { } setter || uses.IsPrivateElsewhere(setter))
        {
            return isBound && uses.HasHiddenSetter(property) != false && ConstructorAnalyzer.HasUnsafeAccessor(property.ContainingType)
                ? SetterKind.Hidden
                : SetterKind.None;
        }

        return !setter.IsInitOnly && uses.CanCall(setter) ? SetterKind.Direct : SetterKind.Accessor;
    }
}
