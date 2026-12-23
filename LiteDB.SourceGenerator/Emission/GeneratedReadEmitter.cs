using System;
using System.Text;

using LiteDB.SourceGenerator.Models;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// Emits the two methods that create an entity: one from a BSON document and one from the stored values the engine
/// read for the entity's fields. Both come from the same code, so they assign the same members in the same order
/// with the same conversions. They differ only in how a field is addressed (<see cref="FieldSource"/>).
/// </summary>
internal static class GeneratedReadEmitter
{
    public static void AppendReadMethods(StringBuilder source, GeneratedShapes shapes, ModelDescriptor model, int index)
    {
        AppendStart(source, model, "DeserializeExecution" + index, "global::LiteDB.BsonDocument document, global::LiteDB.GeneratedExecutionOptions _");
        AppendEntity(source, shapes, model, FieldSource.FromDocument);
        AppendStart(source, model, "ReadExecution" + index, "global::LiteDB.GeneratedDocumentReader reader, global::LiteDB.GeneratedExecutionOptions _");
        AppendEntity(source, shapes, model, static (_, field) => FieldSource.FromReader(field.ToString()));
    }

    public static void AppendStart(StringBuilder source, ModelDescriptor model, string name, string parameters)
    {
        source.AppendLine();
        source.Append("        private static ").Append(model.TypeName).Append(' ').Append(name).Append('(').Append(parameters).AppendLine(")");
        source.AppendLine("        {");
    }

    /// <summary>Append the statements that create and return the entity, and the end of the method.</summary>
    public static void AppendEntity(StringBuilder source, GeneratedShapes shapes, ModelDescriptor model, Func<PropertyDescriptor, int, FieldSource> getField)
    {
        source.Append("            var entity = new ").Append(model.TypeName).AppendLine("();");

        var field = 0;
        foreach (var property in model.Properties)
        {
            if (property.HasSetter)
            {
                AppendProperty(source, shapes, property, getField(property, field), field);
                field++;
            }
        }

        source.AppendLine("            return entity;");
        source.AppendLine("        }");
    }

    private static void AppendProperty(StringBuilder source, GeneratedShapes shapes, PropertyDescriptor property, FieldSource field, int index)
    {
        var assignment = "                entity." + property.Identifier + " = ";
        source.Append("            if (").Append(field.HasValue).AppendLine(")");
        source.AppendLine("            {");

        if (property.Kind is PropertyKind.StringList or PropertyKind.StringArray)
        {
            AppendStrings(source, property.Kind, assignment, field, index);
        }
        else
        {
            source.Append(assignment).Append(GetExpression(shapes, property.Value, field)).AppendLine(";");
        }

        source.AppendLine("            }");
        if (!property.Value.IsValueType)
        {
            source.Append("            else if (").Append(field.IsNull).AppendLine(")");
            source.AppendLine("            {");
            source.Append(assignment).AppendLine("null!;");
            source.AppendLine("            }");
        }
    }

    /// <summary>The expression that creates the C# value of a stored value other than null.</summary>
    public static string GetExpression(GeneratedShapes shapes, ValueDescriptor value, FieldSource field)
    {
        return value.Kind switch
        {
            PropertyKind.DynamicDictionary => "DeserializeDynamicDictionary(" + field.Value + ")!",
            PropertyKind.Dictionary => "Deserialize" + shapes.GetSuffix(value) + "(" + field.Value + ")!",
            PropertyKind.Entity or PropertyKind.List or PropertyKind.Array or PropertyKind.Set => field.Position is null
                ? "Deserialize" + shapes.GetSuffix(value) + "(" + field.Value + ")!"
                : "Read" + shapes.GetSuffix(value) + "(reader, " + field.Position + ")!",
            _ => GetScalarExpression(value, field)
        };
    }

    private static string GetScalarExpression(ValueDescriptor value, FieldSource field)
    {
        return value.ScalarKind switch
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
            ScalarConversionKind.Enum => GetEnumExpression(value, field),
            _ => throw new InvalidOperationException("Unsupported generated execution scalar conversion.")
        };
    }

    private static string GetEnumExpression(ValueDescriptor value, FieldSource field)
    {
        var integerExpression = value.EnumUnderlyingKind switch
        {
            ScalarConversionKind.UInt32 or ScalarConversionKind.Int64 or ScalarConversionKind.UInt64 =>
                "unchecked((" + value.ScalarTypeName + ")" + field.Read("Int64") + ")",
            ScalarConversionKind.Byte or ScalarConversionKind.SByte or ScalarConversionKind.Int16 or
                ScalarConversionKind.UInt16 or ScalarConversionKind.Int32 =>
                "(" + value.ScalarTypeName + ")" + field.Read("Int32"),
            _ => throw new InvalidOperationException("Unsupported generated enum underlying type.")
        };

        return field.IsString + " ? global::System.Enum.Parse<" + value.ScalarTypeName + ">(" + field.Read("String") + ") : " + integerExpression;
    }

    private static void AppendStrings(StringBuilder source, PropertyKind kind, string assignment, FieldSource field, int index)
    {
        if (field.Position is not null)
        {
            source.Append(assignment).Append(field.Read(kind == PropertyKind.StringList ? "StringList" : "StringArray")).AppendLine("!;");
            return;
        }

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

        source.Append(assignment).Append("result").Append(index).AppendLine("!;");
    }
}
