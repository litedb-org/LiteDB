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
    SetterKind Setter,
    string DeclaringTypeName,
    bool IsBound = false)
{
    public PropertyKind Kind => Value.Kind;

    /// <summary>Whether a stored value reaches the entity: through a constructor parameter, the setter, or both.</summary>
    public bool IsRead => IsBound || Setter != SetterKind.None;
}
