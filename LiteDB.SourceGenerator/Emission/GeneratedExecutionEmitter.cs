using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using LiteDB.SourceGenerator.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LiteDB.SourceGenerator.Emission;

internal static class GeneratedExecutionEmitter
{
    /// <summary>The nesting level of the members of an annotated type.</summary>
    private const string RootDepth = "2";

    public static void AppendExecutionMapFactory(StringBuilder source, GeneratedShapes shapes, ModelDescriptor model, int index)
    {
        source.AppendLine();
        source.Append("        private static global::LiteDB.GeneratedEntityMap<").Append(model.TypeName).Append("> CreateExecutionMap").Append(index).AppendLine("()");
        source.AppendLine("        {");
        source.Append("            return new global::LiteDB.GeneratedEntityMap<").Append(model.TypeName).AppendLine(">(");
        source.Append("                SerializeExecution").Append(index).AppendLine(",");
        source.Append("                DeserializeExecution").Append(index).AppendLine(",");
        AppendFields(source, shapes.GetReachableEntities(model));
        source.Append("                ReadExecution").Append(index).AppendLine(");");
        source.AppendLine("        }");
        source.AppendLine();
        source.Append("        private static global::LiteDB.BsonDocument SerializeExecution").Append(index).Append("(").Append(model.TypeName).AppendLine(" entity, global::LiteDB.GeneratedExecutionOptions options)");
        source.AppendLine("        {");
        source.AppendLine("            var document = new global::LiteDB.BsonDocument();");
        AppendSerializeProperties(source, shapes, model, dictionaryDepth: "1", depth: RootDepth);
        source.AppendLine("            return document;");
        source.AppendLine("        }");

        GeneratedReadEmitter.AppendReadMethods(source, shapes, model, index);
    }

    /// <summary>
    /// Append the constructor arguments that name the fields to read: one list, or a list for each entity and which
    /// of them each field holds. A nested entity has "_type" as an extra field after its own.
    /// </summary>
    private static void AppendFields(StringBuilder source, List<ModelDescriptor> entities)
    {
        if (entities.Count == 1)
        {
            source.Append("                new string[] { ").Append(GetFieldNames(entities[0], isNested: false)).AppendLine(" },");
            return;
        }

        source.AppendLine("                new string[][]");
        source.AppendLine("                {");
        for (var entity = 0; entity < entities.Count; entity++)
        {
            source.Append("                    new string[] { ").Append(GetFieldNames(entities[entity], isNested: entity > 0)).AppendLine(" },");
        }

        source.AppendLine("                },");
        source.AppendLine("                new int[][]");
        source.AppendLine("                {");
        for (var entity = 0; entity < entities.Count; entity++)
        {
            var nested = entities[entity].Properties.Where(static property => property.HasSetter)
                .Select(property => property.Value.EntityTypeName is { } name ? entities.FindIndex(1, model => model.TypeName == name) : 0);
            source.Append("                    new int[] { ").Append(string.Join(", ", entity > 0 ? nested.Append(0) : nested)).AppendLine(" },");
        }

        source.AppendLine("                },");
    }

    private static string GetFieldNames(ModelDescriptor model, bool isNested)
    {
        var names = model.Properties.Where(static property => property.HasSetter).Select(static property => property.FieldName);
        return string.Join(", ", (isNested ? names.Append("_type") : names).Select(static name => SymbolDisplay.FormatLiteral(name, true)));
    }

    /// <summary>Append the statements that write every property of "entity" to "document".</summary>
    /// <param name="source">The generated file.</param>
    /// <param name="shapes">The nested entities and collections of all models.</param>
    /// <param name="model">The type of the entity.</param>
    /// <param name="dictionaryDepth">The nesting level of a Dictionary&lt;string, object&gt; member, as C# code.</param>
    /// <param name="depth">The nesting level of all other members, as C# code.</param>
    public static void AppendSerializeProperties(StringBuilder source, GeneratedShapes shapes, ModelDescriptor model, string dictionaryDepth, string depth)
    {
        for (var index = 0; index < model.Properties.Count; index++)
        {
            var property = model.Properties[index];
            var fieldLiteral = SymbolDisplay.FormatLiteral(property.FieldName, true);
            if (property.Value.IsCollection || property.Kind == PropertyKind.Entity)
            {
                // Read the property once: a getter can build its value on every call.
                var member = "member" + index;
                source.Append("            var ").Append(member).Append(" = entity.").Append(property.Identifier).AppendLine(";");
                AppendNullBranch(source, property, member, fieldLiteral);
                source.Append("                document[").Append(fieldLiteral).Append("] = ").Append(GetSerializeExpression(shapes, property.Value, member, depth)).AppendLine(";");
                source.AppendLine("            }");
                continue;
            }

            AppendSerializeProperty(source, property, fieldLiteral, dictionaryDepth, depth);
        }
    }

    private static void AppendSerializeProperty(StringBuilder source, PropertyDescriptor property, string fieldLiteral, string dictionaryDepth, string depth)
    {
        var access = "entity." + property.Identifier;
        if (property.Value.IsValueType)
        {
            source.Append("            document[").Append(fieldLiteral).Append("] = ").Append(GetScalarExpression(property.Value, access)).AppendLine(";");
            return;
        }

        AppendNullBranch(source, property, access, fieldLiteral);
        if (property.Kind == PropertyKind.DynamicDictionary)
        {
            source.Append("                document[").Append(fieldLiteral).Append("] = SerializeDynamicDictionaryCore(").Append(access).Append("!, options, ").Append(dictionaryDepth).AppendLine(");");
        }
        else if (property.Kind is PropertyKind.StringList or PropertyKind.StringArray)
        {
            source.AppendLine("                var array = new global::LiteDB.BsonArray();");
            source.Append("                foreach (var item in ").Append(access).AppendLine(")");
            source.AppendLine("                {");
            if (depth != RootDepth)
            {
                source.Append("                    if (").Append(depth).AppendLine(" >= 20) throw TooDeep(typeof(string));");
            }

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
        }
        else if (property.Value.ScalarKind == ScalarConversionKind.String)
        {
            source.Append("                var text = options.TrimWhitespace ? ").Append(access).Append(".Trim() : ").Append(access).AppendLine(";");
            source.Append("                document[").Append(fieldLiteral).Append("] = options.EmptyStringToNull && text.Length == 0 ? global::LiteDB.BsonValue.Null : new global::LiteDB.BsonValue(text);").AppendLine();
        }
        else
        {
            var value = property.Value.IsNullableScalar ? access + ".Value" : access;
            source.Append("                document[").Append(fieldLiteral).Append("] = ").Append(GetScalarExpression(property.Value, value)).AppendLine(";");
        }

        source.AppendLine("            }");
    }

    /// <summary>Append what happens for null, and the start of the branch for every other value.</summary>
    private static void AppendNullBranch(StringBuilder source, PropertyDescriptor property, string access, string fieldLiteral)
    {
        source.Append("            if (").Append(access).AppendLine(" is null)");
        source.AppendLine("            {");
        source.Append(property.IsId ? "                document[" : "                if (options.SerializeNullValues) document[").Append(fieldLiteral).AppendLine("] = global::LiteDB.BsonValue.Null;");
        source.AppendLine("            }");
        source.AppendLine("            else");
        source.AppendLine("            {");
    }

    /// <summary>The expression that gives the BSON value of a C# value other than null.</summary>
    public static string GetSerializeExpression(GeneratedShapes shapes, ValueDescriptor value, string access, string depth)
    {
        return value.Kind switch
        {
            PropertyKind.DynamicDictionary => "SerializeDynamicDictionaryCore(" + access + "!, options, " + depth + ")",
            PropertyKind.Entity or PropertyKind.List or PropertyKind.Array or PropertyKind.Set or PropertyKind.Dictionary =>
                "Serialize" + shapes.GetSuffix(value) + "(" + access + "!, options, " + depth + ")",
            _ when value.ScalarKind == ScalarConversionKind.String => "SerializeText(" + access + ", options)",
            _ => GetScalarExpression(value, value.IsNullableScalar ? access + ".Value" : access)
        };
    }

    private static string GetScalarExpression(ValueDescriptor descriptor, string value)
    {
        return descriptor.ScalarKind switch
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
            ScalarConversionKind.Enum => GetEnumExpression(descriptor, value),
            _ => throw new InvalidOperationException("Unsupported generated execution scalar conversion.")
        };
    }

    private static string GetEnumExpression(ValueDescriptor descriptor, string value)
    {
        var integerExpression = descriptor.EnumUnderlyingKind switch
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
