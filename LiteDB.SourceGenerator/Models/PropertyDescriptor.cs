namespace LiteDB.SourceGenerator.Models;

internal sealed record PropertyDescriptor(
    string Name,
    string Identifier,
    string FieldName,
    ValueDescriptor Value,
    bool HasBsonId,
    bool IsDeclaringTypeId,
    bool AutoId,
    bool IsId,
    bool HasSetter = true)
{
    public PropertyKind Kind => Value.Kind;
}
