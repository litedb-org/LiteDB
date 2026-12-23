using System;
using System.Text;

using LiteDB.SourceGenerator.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LiteDB.SourceGenerator.Emission;

internal static class GeneratedExecutionEmitter
{
    public static void AppendExecutionMapFactory(StringBuilder source, ModelDescriptor model, int index)
    {
        source.AppendLine();
        source.Append("        private static global::LiteDB.GeneratedEntityMap<").Append(model.TypeName).Append("> CreateExecutionMap").Append(index).AppendLine("()");
        source.AppendLine("        {");
        source.Append("            return new global::LiteDB.GeneratedEntityMap<").Append(model.TypeName).AppendLine(">(");
        source.Append("                SerializeExecution").Append(index).AppendLine(",");
        source.Append("                DeserializeExecution").Append(index).AppendLine(",");
        source.Append("                new string[] { ");
        for (var field = 0; field < model.Properties.Count; field++)
        {
            if (field > 0) source.Append(", ");
            source.Append(SymbolDisplay.FormatLiteral(model.Properties[field].FieldName, true));
        }
        source.AppendLine(" },");
        source.Append("                ReadExecution").Append(index).AppendLine(");");
        source.AppendLine("        }");
        source.AppendLine();
        source.Append("        private static global::LiteDB.BsonDocument SerializeExecution").Append(index).Append("(").Append(model.TypeName).AppendLine(" entity, global::LiteDB.GeneratedExecutionOptions options)");
        source.AppendLine("        {");
        source.AppendLine("            var document = new global::LiteDB.BsonDocument();");

        foreach (var property in model.Properties)
        {
            AppendSerializeExecutionProperty(source, property, SymbolDisplay.FormatLiteral(property.FieldName, true));
        }

        source.AppendLine("            return document;");
        source.AppendLine("        }");

        GeneratedReadEmitter.AppendReadMethods(source, model, index);
    }

    private static void AppendSerializeExecutionProperty(StringBuilder source, PropertyDescriptor property, string fieldLiteral)
    {
        var access = "entity." + property.Identifier;
        if (property.Kind == PropertyKind.DynamicDictionary)
        {
            source.Append("            if (").Append(access).AppendLine(" is null)");
            source.AppendLine("            {");
            source.Append("                if (options.SerializeNullValues) document[").Append(fieldLiteral).AppendLine("] = global::LiteDB.BsonValue.Null;");
            source.AppendLine("            }");
            source.AppendLine("            else");
            source.AppendLine("            {");
            source.Append("                document[").Append(fieldLiteral).Append("] = SerializeDynamicDictionaryCore(").Append(access).AppendLine(", options, 1);");
            source.AppendLine("            }");
            return;
        }

        if (property.Kind is PropertyKind.StringList or PropertyKind.StringArray)
        {
            source.Append("            if (").Append(access).AppendLine(" is null)");
            source.AppendLine("            {");
            source.Append("                if (options.SerializeNullValues) document[").Append(fieldLiteral).AppendLine("] = global::LiteDB.BsonValue.Null;");
            source.AppendLine("            }");
            source.AppendLine("            else");
            source.AppendLine("            {");
            source.AppendLine("                var array = new global::LiteDB.BsonArray();");
            source.Append("                foreach (var item in ").Append(access).AppendLine(")");
            source.AppendLine("                {");
            source.AppendLine("                    if (item is null)");
            source.AppendLine("                    {");
            source.AppendLine("                        array.Add(global::LiteDB.BsonValue.Null);");
            source.AppendLine("                    }");
            source.AppendLine("                    else");
            source.AppendLine("                    {");
            source.AppendLine("                        var text = options.TrimWhitespace ? item.Trim() : item;");
            source.AppendLine("                        array.Add(options.EmptyStringToNull && text.Length == 0 ? global::LiteDB.BsonValue.Null : new global::LiteDB.BsonValue(text));");
            source.AppendLine("                    }");
            source.AppendLine("                }");
            source.Append("                document[").Append(fieldLiteral).AppendLine("] = array;");
            source.AppendLine("            }");
            return;
        }

        if (property.ScalarKind == ScalarConversionKind.String)
        {
            source.Append("            if (").Append(access).AppendLine(" is null)");
            source.AppendLine("            {");
            if (property.IsId)
            {
                source.Append("                document[").Append(fieldLiteral).AppendLine("] = global::LiteDB.BsonValue.Null;");
            }
            else
            {
                source.Append("                if (options.SerializeNullValues) document[").Append(fieldLiteral).AppendLine("] = global::LiteDB.BsonValue.Null;");
            }
            source.AppendLine("            }");
            source.AppendLine("            else");
            source.AppendLine("            {");
            source.Append("                var text = options.TrimWhitespace ? ").Append(access).Append(".Trim() : ").Append(access).AppendLine(";");
            source.Append("                document[").Append(fieldLiteral).Append("] = options.EmptyStringToNull && text.Length == 0 ? global::LiteDB.BsonValue.Null : new global::LiteDB.BsonValue(text);").AppendLine();
            source.AppendLine("            }");
            return;
        }

        if (property.IsNullableScalar || IsReferenceScalar(property.ScalarKind))
        {
            source.Append("            if (").Append(access).AppendLine(" is null)");
            source.AppendLine("            {");
            if (property.IsId)
            {
                source.Append("                document[").Append(fieldLiteral).AppendLine("] = global::LiteDB.BsonValue.Null;");
            }
            else
            {
                source.Append("                if (options.SerializeNullValues) document[").Append(fieldLiteral).AppendLine("] = global::LiteDB.BsonValue.Null;");
            }
            source.AppendLine("            }");
            source.AppendLine("            else");
            source.AppendLine("            {");
            var value = property.IsNullableScalar ? access + ".Value" : access;
            source.Append("                document[").Append(fieldLiteral).Append("] = ").Append(GetSerializeExpression(property, value)).AppendLine(";");
            source.AppendLine("            }");
            return;
        }

        source.Append("            document[").Append(fieldLiteral).Append("] = ").Append(GetSerializeExpression(property, access)).AppendLine(";");
    }

    internal static bool IsReferenceScalar(ScalarConversionKind kind)
    {
        return kind is ScalarConversionKind.String or ScalarConversionKind.ByteArray or ScalarConversionKind.ObjectId;
    }

    private static string GetSerializeExpression(PropertyDescriptor property, string value)
    {
        return property.ScalarKind switch
        {
            ScalarConversionKind.Boolean => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.Byte => "new global::LiteDB.BsonValue((int)" + value + ")",
            ScalarConversionKind.SByte => "new global::LiteDB.BsonValue((int)" + value + ")",
            ScalarConversionKind.Char => "new global::LiteDB.BsonValue(" + value + ".ToString())",
            ScalarConversionKind.Int16 => "new global::LiteDB.BsonValue((int)" + value + ")",
            ScalarConversionKind.UInt16 => "new global::LiteDB.BsonValue((int)" + value + ")",
            ScalarConversionKind.Int32 => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.UInt32 => "new global::LiteDB.BsonValue((long)" + value + ")",
            ScalarConversionKind.Int64 => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.UInt64 => "new global::LiteDB.BsonValue(unchecked((long)" + value + "))",
            ScalarConversionKind.Single => "new global::LiteDB.BsonValue((double)" + value + ")",
            ScalarConversionKind.Double => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.Decimal => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.ByteArray => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.DateTime => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.DateTimeOffset => "SerializeDateTimeOffset(" + value + ")",
            ScalarConversionKind.Guid => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.ObjectId => "new global::LiteDB.BsonValue(" + value + ")",
            ScalarConversionKind.Enum => GetSerializeEnumExpression(property, value),
            _ => throw new InvalidOperationException("Unsupported generated execution scalar conversion.")
        };
    }

    private static string GetSerializeEnumExpression(PropertyDescriptor property, string value)
    {
        var integerExpression = property.EnumUnderlyingKind switch
        {
            ScalarConversionKind.UInt32 or ScalarConversionKind.Int64 =>
                "new global::LiteDB.BsonValue((long)" + value + ")",
            ScalarConversionKind.UInt64 =>
                "new global::LiteDB.BsonValue(unchecked((long)" + value + "))",
            ScalarConversionKind.Byte or ScalarConversionKind.SByte or ScalarConversionKind.Int16 or
                ScalarConversionKind.UInt16 or ScalarConversionKind.Int32 =>
                "new global::LiteDB.BsonValue((int)" + value + ")",
            _ => throw new InvalidOperationException("Unsupported generated enum underlying type.")
        };

        return "options.EnumAsInteger ? " + integerExpression +
            " : new global::LiteDB.BsonValue(" + value + ".ToString())";
    }
}
