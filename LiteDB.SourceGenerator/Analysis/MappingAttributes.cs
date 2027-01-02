using System;
using System.Linq;

using Microsoft.CodeAnalysis;

namespace LiteDB.SourceGenerator.Analysis;

/// <summary>Reads the mapping attributes of a property, also those of the property it overrides.</summary>
internal static class MappingAttributes
{
    public const string BsonId = "LiteDB.BsonIdAttribute";
    public const string BsonField = "LiteDB.BsonFieldAttribute";
    public const string BsonIgnore = "LiteDB.BsonIgnoreAttribute";
    public const string BsonRef = "LiteDB.BsonRefAttribute";
    public const string BsonCtor = "LiteDB.BsonCtorAttribute";

    public static bool Has(IPropertySymbol property, string metadataName) => Get(property, metadataName) is not null;

    public static bool Has(ISymbol symbol, string metadataName) => Find(symbol, metadataName) is not null;

    public static AttributeData? Get(IPropertySymbol property, string metadataName)
    {
        for (var current = property; current is not null; current = current.OverriddenProperty)
        {
            if (Find(current, metadataName) is { } attribute)
            {
                return attribute;
            }
        }

        return null;
    }

    public static string GetFieldName(IPropertySymbol property)
    {
        var fieldAttribute = Get(property, BsonField);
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

    public static bool GetAutoId(IPropertySymbol property)
    {
        var attribute = Get(property, BsonId);
        return attribute?.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not bool autoId
            || autoId;
    }

    /// <summary>The class of an attribute that gives a value for the mapping but does not have it in its arguments.</summary>
    public static INamedTypeSymbol? FindDerived(IPropertySymbol property) =>
        new[] { BsonId, BsonField }.Select(name => (Name: name, Get(property, name)?.AttributeClass))
            .FirstOrDefault(static found => found.AttributeClass is { } type && type.ToDisplayString() != found.Name).AttributeClass;

    /// <summary>Like the runtime mapper, takes an attribute of a derived class too.</summary>
    private static AttributeData? Find(ISymbol symbol, string metadataName)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            for (var current = attribute.AttributeClass; current is not null; current = current.BaseType)
            {
                if (string.Equals(current.ToDisplayString(), metadataName, StringComparison.Ordinal))
                {
                    return attribute;
                }
            }
        }

        return null;
    }
}
