using System;
using System.Text;

using LiteDB.SourceGenerator.Models;

using Microsoft.CodeAnalysis.CSharp;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// Emits the two methods that create an entity: one from a BSON document and one from the stored values the engine
/// read for the entity's fields. Both come from the same code, so they assign the same members in the same order
/// with the same conversions. They differ only in how a field is addressed (<see cref="FieldSource"/>).
/// </summary>
internal static class GeneratedReadEmitter
{
    public static void AppendReadMethods(StringBuilder source, ModelDescriptor model, int index)
    {
        AppendReadMethod(source, model, "DeserializeExecution" + index, "global::LiteDB.BsonDocument document", FromDocument);
        AppendReadMethod(source, model, "ReadExecution" + index, "global::LiteDB.GeneratedDocumentReader reader", FromReader);
    }

    private static void AppendReadMethod(StringBuilder source, ModelDescriptor model, string name, string parameter, Func<PropertyDescriptor, int, FieldSource> getField)
    {
        source.AppendLine();
        source.Append("        private static ").Append(model.TypeName).Append(' ').Append(name).Append('(').Append(parameter).AppendLine(", global::LiteDB.GeneratedExecutionOptions _)");
        source.AppendLine("        {");
        source.Append("            var entity = new ").Append(model.TypeName).AppendLine("();");

        for (var propertyIndex = 0; propertyIndex < model.Properties.Count; propertyIndex++)
        {
            var property = model.Properties[propertyIndex];
            AppendProperty(source, property, getField(property, propertyIndex), propertyIndex);
        }

        source.AppendLine("            return entity;");
        source.AppendLine("        }");
    }

    private static void AppendProperty(StringBuilder source, PropertyDescriptor property, FieldSource field, int propertyIndex)
    {
        var assignment = "                entity." + property.Identifier + " = ";
        source.Append("            if (").Append(field.HasValue).AppendLine(")");
        source.AppendLine("            {");

        if (property.Kind == PropertyKind.DynamicDictionary)
        {
            source.Append(assignment).Append("DeserializeDynamicDictionary(").Append(field.Value).AppendLine(")!;");
        }
        else if (property.Kind is PropertyKind.StringList or PropertyKind.StringArray)
        {
            field.AppendStrings(source, property.Kind, assignment, propertyIndex);
        }
        else
        {
            source.Append(assignment).Append(GetExpression(property, field)).AppendLine(";");
        }

        source.AppendLine("            }");
        if (property.IsNullableScalar || GeneratedExecutionEmitter.IsReferenceScalar(property.ScalarKind) ||
            property.Kind is PropertyKind.StringList or PropertyKind.StringArray or PropertyKind.DynamicDictionary)
        {
            source.Append("            else if (").Append(field.IsNull).AppendLine(")");
            source.AppendLine("            {");
            source.Append(assignment).AppendLine("null!;");
            source.AppendLine("            }");
        }
    }

    private static string GetExpression(PropertyDescriptor property, FieldSource field)
    {
        return property.ScalarKind switch
        {
            ScalarConversionKind.Boolean => field.Read("Boolean"),
            ScalarConversionKind.Byte => "(byte)" + field.Read("Int32"),
            ScalarConversionKind.SByte => "(sbyte)" + field.Read("Int32"),
            ScalarConversionKind.Char => field.Read("String") + "[0]",
            ScalarConversionKind.Int16 => "(short)" + field.Read("Int32"),
            ScalarConversionKind.UInt16 => "(ushort)" + field.Read("Int32"),
            ScalarConversionKind.Int32 => field.Read("Int32"),
            ScalarConversionKind.UInt32 => "(uint)" + field.Read("Int64"),
            ScalarConversionKind.Int64 => field.Read("Int64"),
            ScalarConversionKind.UInt64 => "unchecked((global::System.UInt64)" + field.Read("Int64") + ")",
            ScalarConversionKind.Single => "(float)" + field.Read("Double"),
            ScalarConversionKind.Double => field.Read("Double"),
            ScalarConversionKind.Decimal => field.Read("Decimal"),
            ScalarConversionKind.String => field.Read("String"),
            ScalarConversionKind.ByteArray => field.Read("Binary"),
            ScalarConversionKind.DateTime => field.Read("DateTime"),
            ScalarConversionKind.DateTimeOffset => "new global::System.DateTimeOffset(" + field.Read("DateTime") + ".ToUniversalTime())",
            ScalarConversionKind.Guid => field.Read("Guid"),
            ScalarConversionKind.ObjectId => field.Read("ObjectId"),
            ScalarConversionKind.Enum => GetEnumExpression(property, field),
            _ => throw new InvalidOperationException("Unsupported generated execution scalar conversion.")
        };
    }

    private static string GetEnumExpression(PropertyDescriptor property, FieldSource field)
    {
        var integerExpression = property.EnumUnderlyingKind switch
        {
            ScalarConversionKind.UInt32 or ScalarConversionKind.Int64 or ScalarConversionKind.UInt64 =>
                "unchecked((" + property.ScalarTypeName + ")" + field.Read("Int64") + ")",
            ScalarConversionKind.Byte or ScalarConversionKind.SByte or ScalarConversionKind.Int16 or
                ScalarConversionKind.UInt16 or ScalarConversionKind.Int32 =>
                "(" + property.ScalarTypeName + ")" + field.Read("Int32"),
            _ => throw new InvalidOperationException("Unsupported generated enum underlying type.")
        };

        return field.IsString + " ? global::System.Enum.Parse<" + property.ScalarTypeName + ">(" + field.Read("String") + ") : " + integerExpression;
    }

    private static FieldSource FromDocument(PropertyDescriptor property, int propertyIndex)
    {
        var value = "value" + propertyIndex;
        var lookup = "document.TryGetValue(" + SymbolDisplay.FormatLiteral(property.FieldName, true) + ", out ";
        return new FieldSource(
            hasValue: lookup + "var " + value + ") && " + value + ".IsNull == false",
            isNull: lookup + value + ") && " + value + ".IsNull",
            isString: value + ".IsString",
            value: value,
            read: type => value + ".As" + type,
            appendStrings: AppendDocumentStrings);
    }

    private static FieldSource FromReader(PropertyDescriptor property, int propertyIndex)
    {
        return new FieldSource(
            hasValue: "reader.HasValue(" + propertyIndex + ")",
            isNull: "reader.IsNull(" + propertyIndex + ")",
            isString: "reader.IsString(" + propertyIndex + ")",
            value: "reader.ReadValue(" + propertyIndex + ")",
            read: type => "reader.Read" + type + "(" + propertyIndex + ")",
            appendStrings: static (source, kind, assignment, index) => source.Append(assignment)
                .Append(kind == PropertyKind.StringList ? "reader.ReadStringList(" : "reader.ReadStringArray(").Append(index).AppendLine(");"));
    }

    private static void AppendDocumentStrings(StringBuilder source, PropertyKind kind, string assignment, int index)
    {
        if (kind == PropertyKind.StringList)
        {
            source.Append("                var result").Append(index).Append(" = new global::System.Collections.Generic.List<string>(value").Append(index).AppendLine(".AsArray.Count);");
            source.Append("                foreach (var item in value").Append(index).AppendLine(".AsArray)");
            source.AppendLine("                {");
            source.Append("                    result").Append(index).AppendLine(".Add(item.IsNull ? null! : item.AsString);");
            source.AppendLine("                }");
        }
        else
        {
            source.Append("                var array").Append(index).Append(" = value").Append(index).AppendLine(".AsArray;");
            source.Append("                var result").Append(index).Append(" = new string[array").Append(index).AppendLine(".Count];");
            source.Append("                for (var index = 0; index < array").Append(index).AppendLine(".Count; index++)");
            source.AppendLine("                {");
            source.Append("                    var item = array").Append(index).AppendLine("[index];");
            source.Append("                    result").Append(index).AppendLine("[index] = item.IsNull ? null! : item.AsString;");
            source.AppendLine("                }");
        }

        source.Append(assignment).Append("result").Append(index).AppendLine(";");
    }

    /// <summary>The C# expressions that address one field of the method's input.</summary>
    private sealed class FieldSource(
        string hasValue,
        string isNull,
        string isString,
        string value,
        Func<string, string> read,
        Action<StringBuilder, PropertyKind, string, int> appendStrings)
    {
        public string HasValue { get; } = hasValue;

        public string IsNull { get; } = isNull;

        /// <summary>Whether a field that has a value is a string.</summary>
        public string IsString { get; } = isString;

        /// <summary>The field as a BSON value.</summary>
        public string Value { get; } = value;

        /// <summary>The field converted like the BsonValue property "As" + type.</summary>
        public string Read(string type) => read(type);

        /// <summary>Append the statements that assign an array of strings.</summary>
        public void AppendStrings(StringBuilder source, PropertyKind kind, string assignment, int index) => appendStrings(source, kind, assignment, index);
    }
}
