using System;
using System.Text;

using LiteDB.SourceGenerator.Models;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// Emits the methods for one type of array, list, set or dictionary. They create the collections the runtime mapper
/// creates, with loops instead of reflection.
/// </summary>
internal static class GeneratedCollectionEmitter
{
    private const string Generic = "global::System.Collections.Generic.";

    public static void AppendMethods(StringBuilder source, GeneratedShapes shapes, ValueDescriptor collection)
    {
        AppendSerialize(source, shapes, collection);
        if (collection.Kind == PropertyKind.Dictionary)
        {
            AppendDeserializeDictionary(source, shapes, collection);
            return;
        }

        AppendStart(source, collection, "Deserialize" + shapes.GetSuffix(collection), "global::LiteDB.BsonValue value");
        var isVector = collection.Kind == PropertyKind.Array && collection.Item!.TypeName == "global::System.Single";
        if (isVector)
        {
            source.AppendLine("            if (value.IsVector) return value.AsVector;");
        }

        source.AppendLine("            var array = AsArray(value);");
        AppendCreate(source, collection, "array.Count");
        source.AppendLine("            for (var index = 0; index < array.Count; index++)");
        source.AppendLine("            {");
        source.AppendLine("                var item = array[index];");
        AppendAdd(source, shapes, collection, FieldSource.FromVariable("item"));

        AppendStart(source, collection, "Read" + shapes.GetSuffix(collection), "global::LiteDB.GeneratedDocumentReader reader, int field");
        if (isVector)
        {
            source.AppendLine("            return reader.ReadSingleArray(field);");
            source.AppendLine("        }");
            return;
        }

        source.AppendLine("            var item = reader.ReadItems(field, out var count);");
        AppendCreate(source, collection, "count");
        source.AppendLine("            for (var index = 0; index < count; index++)");
        source.AppendLine("            {");
        source.AppendLine("                if (index > 0) item = reader.NextItem(item);");
        AppendAdd(source, shapes, collection, FieldSource.FromReader("item"));
    }

    private static void AppendSerialize(StringBuilder source, GeneratedShapes shapes, ValueDescriptor collection)
    {
        var item = collection.Item!;
        var isDictionary = collection.Kind == PropertyKind.Dictionary;
        source.AppendLine();
        source.Append("        private static global::LiteDB.BsonValue Serialize").Append(shapes.GetSuffix(collection)).Append('(').Append(collection.TypeName).AppendLine(" values, global::LiteDB.GeneratedExecutionOptions options, int depth)");
        source.AppendLine("        {");
        if (isDictionary && collection.IsInterface)
        {
            // The runtime mapper stores any other implementation as an array, which it cannot read back.
            source.AppendLine("            if (!(values is global::System.Collections.IDictionary)) throw new global::System.NotSupportedException(\"The dictionary type '\" + values.GetType().FullName + \"' does not implement System.Collections.IDictionary.\");");
        }

        source.Append("            var result = new global::LiteDB.").Append(isDictionary ? "BsonDocument" : "BsonArray").AppendLine("();");
        source.AppendLine("            foreach (var item in values)");
        source.AppendLine("            {");
        source.Append("                if (depth >= 20) throw TooDeep(typeof(").Append(item.TypeName).AppendLine("));");
        var access = "item";
        if (isDictionary)
        {
            source.AppendLine("                if (result.ContainsKey(item.Key)) throw new global::LiteDB.LiteException(0, \"Dictionary keys serialize to the same BSON field name '\" + item.Key + \"'.\");");
            source.AppendLine("                var value = item.Value;");
            access = "value";
        }

        var expression = GeneratedExecutionEmitter.GetSerializeExpression(shapes, item, access, "depth + 1");
        source.Append(isDictionary ? "                result[item.Key] = " : "                result.Add(");
        source.Append(item.IsValueType ? expression : access + " is null ? global::LiteDB.BsonValue.Null : " + expression);
        source.AppendLine(isDictionary ? ";" : ");");
        source.AppendLine("            }");
        source.AppendLine("            return result;");
        source.AppendLine("        }");
    }

    private static void AppendDeserializeDictionary(StringBuilder source, GeneratedShapes shapes, ValueDescriptor collection)
    {
        AppendStart(source, collection, "Deserialize" + shapes.GetSuffix(collection), "global::LiteDB.BsonValue value");
        source.AppendLine("            var document = AsDocument(value);");
        source.Append("            var result = new ").Append(GetCreatedType(collection)).AppendLine("();");
        source.AppendLine("            foreach (var pair in document.GetElements())");
        source.AppendLine("            {");
        source.AppendLine("                var item = pair.Value;");
        source.Append("                result[pair.Key] = ").Append(GetItemExpression(shapes, collection, FieldSource.FromVariable("item"))).AppendLine(";");
        AppendEnd(source);
    }

    private static void AppendAdd(StringBuilder source, GeneratedShapes shapes, ValueDescriptor collection, FieldSource item)
    {
        source.Append(collection.Kind == PropertyKind.Array ? "                result[index] = " : "                result.Add(");
        source.Append(GetItemExpression(shapes, collection, item)).AppendLine(collection.Kind == PropertyKind.Array ? ";" : ");");
        AppendEnd(source);
    }

    /// <summary>
    /// The expression for an item. For null, a value type has the result of the runtime mapper: List.Add and the
    /// indexer of a dictionary fail, Array.SetValue and HashSet.Add, called by reflection, take the default value.
    /// </summary>
    private static string GetItemExpression(GeneratedShapes shapes, ValueDescriptor collection, FieldSource field)
    {
        var item = collection.Item!;
        var whenNull = item.IsValueType && collection.Kind is PropertyKind.List or PropertyKind.Dictionary
            ? "throw NullItem(typeof(" + collection.TypeName + "))"
            : "default(" + item.TypeName + ")!";
        return field.IsNull + " ? " + whenNull + " : (" + GeneratedReadEmitter.GetExpression(shapes, item, field) + ")";
    }

    private static void AppendStart(StringBuilder source, ValueDescriptor collection, string name, string parameters)
    {
        source.AppendLine();
        source.Append("        private static ").Append(GetCreatedType(collection)).Append(' ').Append(name).Append('(').Append(parameters).AppendLine(")");
        source.AppendLine("        {");
    }

    private static void AppendCreate(StringBuilder source, ValueDescriptor collection, string count)
    {
        source.Append("            var result = new ");
        if (collection.Kind == PropertyKind.Array)
        {
            // An array of arrays has its length in the first brackets.
            var item = collection.Item!.TypeName;
            var end = item.Length;
            while (item.Substring(0, end).EndsWith("[]", StringComparison.Ordinal))
            {
                end -= 2;
            }

            source.Append(item.Substring(0, end)).Append('[').Append(count).Append(']').Append(item.Substring(end)).AppendLine(";");
            return;
        }

        source.Append(GetCreatedType(collection)).Append('(').Append(collection.Kind == PropertyKind.List ? count : "").AppendLine(");");
    }

    private static void AppendEnd(StringBuilder source)
    {
        source.AppendLine("            }");
        source.AppendLine("            return result;");
        source.AppendLine("        }");
    }

    private static string GetCreatedType(ValueDescriptor collection) => collection.Kind switch
    {
        PropertyKind.List => Generic + "List<" + collection.Item!.TypeName + ">",
        PropertyKind.Set => Generic + "HashSet<" + collection.Item!.TypeName + ">",
        PropertyKind.Dictionary => Generic + "Dictionary<string, " + collection.Item!.TypeName + ">",
        _ => collection.TypeName
    };
}
