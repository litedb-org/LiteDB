using System.Text;

using LiteDB.SourceGenerator.Models;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// Emits the methods for entities that other entities hold. They write what the runtime mapper writes for a nested
/// object and refuse an instance of a derived type, which the runtime mapper would store with its type name.
/// </summary>
internal static class GeneratedNestedEmitter
{
    public static void AppendRegistration(StringBuilder source, ModelDescriptor model, int index)
    {
        source.Append("            mapper.RegisterGeneratedNestedMap(CreateNested").Append(index).Append("(), new global::LiteDB.GeneratedEntityMap<").Append(model.TypeName).AppendLine(">(");
        source.Append("                (entity, options) => SerializeNested").Append(index).Append("(entity, options, 1), (document, _) => DeserializeNested").Append(index).AppendLine("(document)));");
    }

    public static void AppendMethods(StringBuilder source, GeneratedShapes shapes, ModelDescriptor model, int index)
    {
        var type = "typeof(" + model.TypeName + ")";
        source.AppendLine();
        source.Append("        private static global::LiteDB.BsonDocument SerializeNested").Append(index).Append('(').Append(model.TypeName).AppendLine(" entity, global::LiteDB.GeneratedExecutionOptions options, int depth)");
        source.AppendLine("        {");
        if (!model.IsSealed)
        {
            source.Append("            if (entity.GetType() != ").Append(type).Append(") throw DerivedType(entity.GetType(), ").Append(type).AppendLine(");");
        }

        source.Append("            if (depth > 20) throw TooDeep(").Append(type).AppendLine(");");
        source.AppendLine("            var document = new global::LiteDB.BsonDocument();");
        GeneratedExecutionEmitter.AppendSerializeProperties(source, shapes, model, dictionaryDepth: "depth + 1", depth: "depth + 1");
        source.Append("            if (depth == 20 && document.Count > 0) throw TooDeep(").Append(type).AppendLine(");");
        source.AppendLine("            return document;");
        source.AppendLine("        }");

        GeneratedReadEmitter.AppendStart(source, model, "DeserializeNested" + index, "global::LiteDB.BsonValue value");
        source.AppendLine("            var document = AsDocument(value);");
        source.Append("            if (document.TryGetValue(\"_type\", out var type) && type.IsString) RequireType(type.AsString, ").Append(type).AppendLine(");");
        var access = new EntityAccess(model, "Nested" + index);
        GeneratedReadEmitter.AppendEntity(source, shapes, access, FieldSource.FromDocument);

        GeneratedReadEmitter.AppendStart(source, model, "ReadNested" + index, "global::LiteDB.GeneratedDocumentReader reader, int field");
        source.AppendLine("            var first = reader.ReadDocument(field);");
        var typeField = FieldSource.FromReader("first + " + CountFields(model));
        source.Append("            if (").Append(typeField.IsString).Append(") RequireType(").Append(typeField.Read("String")).Append(", ").Append(type).AppendLine(");");
        GeneratedReadEmitter.AppendEntity(source, shapes, access, static (_, field) => FieldSource.FromReader("first + " + field));
        access.AppendAccessors(source);
    }

    /// <summary>
    /// Append the methods that all nested entities and collections share. The runtime mapper counts every document,
    /// array and value as a level and refuses the 21st, so the 20th must be empty.
    /// </summary>
    public static void AppendHelpers(StringBuilder source)
    {
        source.AppendLine("""

                    private static global::LiteDB.BsonValue SerializeText(string value, global::LiteDB.GeneratedExecutionOptions options)
                    {
                        var text = options.TrimWhitespace ? value.Trim() : value;
                        return options.EmptyStringToNull && text.Length == 0 ? global::LiteDB.BsonValue.Null : new global::LiteDB.BsonValue(text);
                    }

                    private static global::LiteDB.BsonDocument AsDocument(global::LiteDB.BsonValue value) =>
                        value as global::LiteDB.BsonDocument ?? throw new global::System.InvalidCastException("A stored " + value.Type + " cannot be read as a document.");

                    private static global::LiteDB.BsonArray AsArray(global::LiteDB.BsonValue value) =>
                        value as global::LiteDB.BsonArray ?? throw new global::System.InvalidCastException("A stored " + value.Type + " cannot be read as an array.");

                    private static void RequireType(string storedType, global::System.Type type)
                    {
                        if (storedType == type.FullName + ", " + type.Assembly.GetName().Name) return;
                        throw new global::System.NotSupportedException("A document holds the type '" + storedType + "' where '" + type.FullName + "' is declared. Source-generated mapping reads only the declared type of a nested object. Use GetCollection<T> for this collection.");
                    }

                    private static global::System.Exception DerivedType(global::System.Type actual, global::System.Type declared) =>
                        new global::System.NotSupportedException("An object of the type '" + actual.FullName + "' is held where '" + declared.FullName + "' is declared. Source-generated mapping would lose the members of a derived type. Use GetCollection<T> for this collection.");

                    private static global::System.Exception NullItem(global::System.Type collection) =>
                        new global::System.InvalidCastException("A stored null cannot be read as an item of '" + collection + "'.");

                    private static global::System.Exception TooDeep(global::System.Type type) =>
                        new global::LiteDB.LiteException(global::LiteDB.LiteException.DOCUMENT_MAX_DEPTH, "Document has more than 20 nested documents in '" + type.FullName + "'. Check for circular references (use DbRef).");
            """);
    }

    private static int CountFields(ModelDescriptor model)
    {
        var count = 0;
        foreach (var property in model.Properties)
        {
            if (property.IsRead)
            {
                count++;
            }
        }

        return count;
    }
}
