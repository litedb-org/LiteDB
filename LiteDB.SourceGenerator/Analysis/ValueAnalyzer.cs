using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using LiteDB.SourceGenerator.Models;
using LiteDB.SourceGenerator.Utilities;

using Microsoft.CodeAnalysis;

namespace LiteDB.SourceGenerator.Analysis;

/// <summary>
/// Describes the types one annotated type uses for its properties and collects the nested entities among them. A shape
/// is supported only if the generated code can do what the runtime mapper does with it.
/// </summary>
internal sealed class ValueAnalyzer(Compilation compilation, CancellationToken cancellationToken)
{
    // Null while a type is being analyzed, so that a type that contains itself is analyzed once.
    private readonly Dictionary<string, ModelDescriptor?> _nested = new(StringComparer.Ordinal);

    public MemberUseAnalyzer Uses { get; } = new(compilation);

    public EquatableArray<ModelDescriptor> GetNestedModels() =>
        new(_nested.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => pair.Value!));

    /// <summary>Describe a type, or return null and why it is not supported.</summary>
    /// <param name="type">The declared type.</param>
    /// <param name="isItem">Whether it is the type of an item or of a dictionary's values, not of a property.</param>
    /// <param name="reason">What is not supported about the type.</param>
    public ValueDescriptor? Describe(ITypeSymbol type, bool isItem, out string? reason)
    {
        cancellationToken.ThrowIfCancellationRequested();
        reason = null;

        var typeName = SymbolNameFormatter.GetTypeName(type);
        var kind = PropertyTypeAnalyzer.GetPropertyKind(type);
        if (kind != PropertyKind.Unsupported && !(isItem && kind is PropertyKind.StringList or PropertyKind.StringArray))
        {
            var scalarKind = PropertyTypeAnalyzer.GetScalarConversionKind(type, out var isNullable);
            return new ValueDescriptor(typeName, kind, scalarKind, PropertyTypeAnalyzer.GetEnumUnderlyingConversionKind(type),
                PropertyTypeAnalyzer.GetScalarTypeName(type), isNullable);
        }

        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1)
            {
                reason = "only arrays with one dimension are supported";
                return null;
            }

            if (array.ElementType.SpecialType == SpecialType.System_SByte)
            {
                reason = "the runtime mapper stores it as binary data; use List<sbyte>";
                return null;
            }

            return DescribeCollection(typeName, PropertyKind.Array, isInterface: false, array.ElementType, out reason);
        }

        if (type is not INamedTypeSymbol named)
        {
            reason = "it is not a class";
            return null;
        }

        if (PropertyTypeAnalyzer.GetCollectionKind(named) is { } collectionKind)
        {
            var isInterface = named.TypeKind == TypeKind.Interface;
            var item = named.TypeArguments[named.TypeArguments.Length - 1];
            if (collectionKind == PropertyKind.Dictionary && named.TypeArguments[0].SpecialType != SpecialType.System_String)
            {
                reason = "only string keys are supported";
                return null;
            }

            if (isInterface && collectionKind != PropertyKind.Dictionary &&
                item.SpecialType is SpecialType.System_Byte or SpecialType.System_SByte or SpecialType.System_Char)
            {
                reason = "the runtime mapper stores it as binary data or text when it holds an array or a string; use List<T>";
                return null;
            }

            return DescribeCollection(typeName, collectionKind, isInterface, item, out reason);
        }

        reason = DescribeEntity(named, typeName);
        return reason is null ? new ValueDescriptor(typeName, PropertyKind.Entity) : null;
    }

    private ValueDescriptor? DescribeCollection(string typeName, PropertyKind kind, bool isInterface, ITypeSymbol itemType, out string? reason)
    {
        if (Describe(itemType, isItem: true, out reason) is { } item)
        {
            return new ValueDescriptor(typeName, kind, IsInterface: isInterface, Item: item);
        }

        reason = $"it contains '{itemType.ToDisplayString()}': {reason}";
        return null;
    }

    private string? DescribeEntity(INamedTypeSymbol type, string typeName)
    {
        if (_nested.ContainsKey(typeName))
        {
            return null;
        }

        _nested.Add(typeName, null);
        var model = new NestedModelAnalyzer(this).Describe(type, typeName, out var reason);
        _nested[typeName] = model;
        return reason;
    }
}
