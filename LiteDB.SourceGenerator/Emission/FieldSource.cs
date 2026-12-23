using System;

using LiteDB.SourceGenerator.Models;

using Microsoft.CodeAnalysis.CSharp;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// The C# expressions that address one stored value: a BSON value, or a position in the values the engine read. All
/// code that creates entities is emitted once for each of the two.
/// </summary>
internal sealed class FieldSource
{
    private readonly string _readPrefix;
    private readonly string _readSuffix;

    private FieldSource(string hasValue, string isNull, string isString, string value, string readPrefix, string readSuffix, string? position)
    {
        HasValue = hasValue;
        IsNull = isNull;
        IsString = isString;
        Value = value;
        Position = position;
        _readPrefix = readPrefix;
        _readSuffix = readSuffix;
    }

    public string HasValue { get; }

    public string IsNull { get; }

    /// <summary>Whether a value other than null is a string.</summary>
    public string IsString { get; }

    /// <summary>The value as a BSON value.</summary>
    public string Value { get; }

    /// <summary>The reader's position of the value, or null for a BSON value.</summary>
    public string? Position { get; }

    /// <summary>The value converted like the BsonValue property "As" + type.</summary>
    public string Read(string type) => _readPrefix + type + _readSuffix;

    /// <summary>A field of the variable "document", which it assigns to a variable of its own.</summary>
    public static FieldSource FromDocument(PropertyDescriptor property, int propertyIndex)
    {
        var value = "value" + propertyIndex;
        var lookup = "document.TryGetValue(" + SymbolDisplay.FormatLiteral(property.FieldName, true) + ", out ";
        return new FieldSource(
            hasValue: lookup + "var " + value + ") && " + value + ".IsNull == false",
            isNull: lookup + value + ") && " + value + ".IsNull",
            isString: value + ".IsString",
            value: value,
            readPrefix: value + ".As",
            readSuffix: "",
            position: null);
    }

    /// <summary>A variable that holds a BSON value.</summary>
    public static FieldSource FromVariable(string value) =>
        new(value + ".IsNull == false", value + ".IsNull", value + ".IsString", value, value + ".As", "", null);

    /// <summary>A position of the variable "reader".</summary>
    public static FieldSource FromReader(string position) => new(
        hasValue: "reader.HasValue(" + position + ")",
        isNull: "reader.IsNull(" + position + ")",
        isString: "reader.IsString(" + position + ")",
        value: "reader.ReadValue(" + position + ")",
        readPrefix: "reader.Read",
        readSuffix: "(" + position + ")",
        position: position);
}
