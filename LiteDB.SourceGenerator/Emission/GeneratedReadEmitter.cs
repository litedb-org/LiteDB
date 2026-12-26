using System;
using System.Linq;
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
        var access = new EntityAccess(model, "Execution" + index);
        AppendEntity(source, shapes, access, FieldSource.FromDocument);
        AppendStart(source, model, "ReadExecution" + index, "global::LiteDB.GeneratedDocumentReader reader, global::LiteDB.GeneratedExecutionOptions _");
        AppendEntity(source, shapes, access, static (_, field) => FieldSource.FromReader(field.ToString()));
        access.AppendAccessors(source);
    }

    public static void AppendStart(StringBuilder source, ModelDescriptor model, string name, string parameters)
    {
        source.AppendLine();
        source.Append("        private static ").Append(model.TypeName).Append(' ').Append(name).Append('(').Append(parameters).AppendLine(")");
        source.AppendLine("        {");
    }

    /// <summary>
    /// Append the statements that create and return the entity, and the end of the method. Like in the runtime mapper,
    /// the arguments of the constructor are read first, in the order of its parameters. Then every other property with a
    /// stored value is set in the order of the properties.
    /// </summary>
    public static void AppendEntity(StringBuilder source, GeneratedShapes shapes, EntityAccess access, Func<PropertyDescriptor, int, FieldSource> getField)
    {
        var properties = access.Model.Properties.Where(static property => property.IsRead).ToList();
        var arguments = access.Model.Constructor.Parameters.Select(name => properties.FindIndex(property => property.Name == name)).ToArray();
        foreach (var index in arguments)
        {
            AppendArgument(source, shapes, access.Model, properties[index], getField(properties[index], index), index);
        }

        source.Append("            var entity = ").Append(access.GetCreation(arguments.Select(index => GetArgument(properties[index], index)))).AppendLine(";");

        for (var index = 0; index < properties.Count; index++)
        {
            var property = properties[index];
            if (property.IsBound)
            {
                AppendHeldProperty(source, access, property, index);
                continue;
            }

            var (start, end) = access.GetAssignment(property);
            AppendProperty(source, shapes, access.Model, property, getField(property, index), index, "                " + start, end);
        }

        source.AppendLine("            return entity;");
        source.AppendLine("        }");
    }

    /// <summary>
    /// Append the variables for the argument of a constructor parameter: the value, which for a missing field is the
    /// default of the type and not of the parameter, and whether the setter has to be called with it.
    /// </summary>
    private static void AppendArgument(StringBuilder source, GeneratedShapes shapes, ModelDescriptor model, PropertyDescriptor property, FieldSource field, int index)
    {
        source.Append("            ").Append(property.Value.TypeName).Append(" argument").Append(index).AppendLine(" = default!;");
        var isStored = "";
        if (property.Setter != SetterKind.None)
        {
            source.Append("            var isStored").Append(index).AppendLine(" = false;");
            isStored = "                isStored" + index + " = true;";
        }

        AppendProperty(source, shapes, model, property, field, index, "                argument" + index + " = ", ";", isStored);
    }

    private static string GetArgument(PropertyDescriptor property, int index) => "argument" + index + (property.Value.IsValueType ? "" : "!");

    /// <summary>
    /// Append the call of the setter after the constructor, which the runtime mapper leaves out only if the property
    /// already returns the argument.
    /// </summary>
    private static void AppendHeldProperty(StringBuilder source, EntityAccess access, PropertyDescriptor property, int index)
    {
        if (property.Setter == SetterKind.None)
        {
            return;
        }

        var (start, end) = access.GetAssignment(property);
        var equals = property.Value.ScalarKind == ScalarConversionKind.None
            ? "object.Equals("
            : "global::System.Collections.Generic.EqualityComparer<" + property.Value.TypeName + ">.Default.Equals(";
        source.Append("            if (isStored").Append(index).Append(property.Setter == SetterKind.Hidden ? " && " + access.GetHasSetter(property) : "").AppendLine(")");
        source.AppendLine("            {");
        source.Append("                bool isHeld").Append(index).AppendLine(";");
        source.Append("                try { isHeld").Append(index).Append(" = ").Append(equals).Append("entity.").Append(property.Identifier).Append(property.Value.IsValueType ? "" : "!").Append(", ").Append(GetArgument(property, index)).AppendLine("); }");
        source.Append("                catch (global::System.Exception) { isHeld").Append(index).AppendLine(" = false; }");
        source.Append("                if (!isHeld").Append(index).Append(") ").Append(start).Append(GetArgument(property, index)).AppendLine(end);
        source.AppendLine("            }");
    }

    private static void AppendProperty(StringBuilder source, GeneratedShapes shapes, ModelDescriptor model, PropertyDescriptor property, FieldSource field, int index, string start, string end, string then = "")
    {
        source.Append("            if (").Append(field.HasValue).AppendLine(")");
        source.AppendLine("            {");

        if (property.Kind is PropertyKind.StringList or PropertyKind.StringArray)
        {
            AppendStrings(source, property.Kind, start, end, field, index);
        }
        else if (property.Value.ScalarKind != ScalarConversionKind.None)
        {
            source.Append(start).Append(field.Convert(GetMemberName(model, property), variable => GetScalarExpression(property.Value, variable))).AppendLine(end);
        }
        else
        {
            source.Append(start).Append(GetExpression(shapes, property.Value, field)).AppendLine(end);
        }

        AppendEnd(source, then);
        if (!property.Value.IsValueType)
        {
            source.Append("            else if (").Append(field.IsNull).AppendLine(")");
            source.AppendLine("            {");
            source.Append(start).Append("null!").AppendLine(end);
            AppendEnd(source, then);
        }
    }

    /// <summary>The member as the runtime mapper names it when a stored value cannot be converted.</summary>
    private static string GetMemberName(ModelDescriptor model, PropertyDescriptor property) =>
        model.TypeName.Substring(model.TypeName.LastIndexOfAny(['.', ':']) + 1).TrimStart('@') + "." + property.Name;

    private static void AppendEnd(StringBuilder source, string then)
    {
        if (then.Length > 0)
        {
            source.AppendLine(then);
        }

        source.AppendLine("            }");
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

    /// <summary>
    /// Converts a stored value like the runtime mapper. The types that it only reads from a value of the same BSON type
    /// also accept other numbers here, as long as they do not change.
    /// </summary>
    private static string GetScalarExpression(ValueDescriptor value, FieldSource field)
    {
        return value.ScalarKind switch
        {
            ScalarConversionKind.Boolean => field.Read("Boolean"),
            // Convert rounds and parses these in the same way on the way over Int64, and that needs no boxed number.
            ScalarConversionKind.Byte or ScalarConversionKind.SByte or ScalarConversionKind.Int16 or ScalarConversionKind.UInt16 or
                ScalarConversionKind.UInt32 => "global::System.Convert.To" + value.ScalarKind + "(" + field.Read("Int64") + ")",
            ScalarConversionKind.Char => field.IsString + " ? global::System.Convert.ToChar(" + field.Read("String") + ") : global::System.Convert.ToChar(" + field.Value + ".RawValue)",
            ScalarConversionKind.Int32 or ScalarConversionKind.Int64 or ScalarConversionKind.Single or ScalarConversionKind.Double or
                ScalarConversionKind.Decimal => "global::LiteDB.GeneratedConversion.To" + value.ScalarKind + "(" + field.Arguments + ")",
            ScalarConversionKind.UInt64 => "unchecked((global::System.UInt64)" + field.Read("Int64") + ")",
            ScalarConversionKind.String => field.Read("String"),
            ScalarConversionKind.ByteArray => field.Position is null ? "(global::System.Byte[])" + field.Value + ".RawValue" : field.Read("Binary"),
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
        // An enum value of UInt64 is stored as the Int64 with the same bits.
        var number = value.EnumUnderlyingKind == ScalarConversionKind.UInt64
            ? "unchecked((" + value.ScalarTypeName + ")" + field.Read("Int64") + ")"
            : "(" + value.ScalarTypeName + ")checked((global::System." + value.EnumUnderlyingKind + ")" + field.Read("Int64") + ")";

        return field.IsString + " ? global::System.Enum.Parse<" + value.ScalarTypeName + ">(" + field.Read("String") + ") : " +
            field.IsNumber + " ? " + number + " : (" + value.ScalarTypeName + ")" + field.Value + ".RawValue";
    }

    private static void AppendStrings(StringBuilder source, PropertyKind kind, string start, string end, FieldSource field, int index)
    {
        if (field.Position is not null)
        {
            source.Append(start).Append(field.Read(kind == PropertyKind.StringList ? "StringList" : "StringArray")).Append('!').AppendLine(end);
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

        source.Append(start).Append("result").Append(index).Append('!').AppendLine(end);
    }
}
