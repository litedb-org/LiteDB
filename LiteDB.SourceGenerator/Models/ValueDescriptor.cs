namespace LiteDB.SourceGenerator.Models;

/// <summary>
/// What a property, an item of a collection or a value of a dictionary holds. <see cref="TypeName"/> is the declared
/// type without nullable annotations. An entity is described once per model, in <see cref="ModelDescriptor.Nested"/>.
/// </summary>
internal sealed record ValueDescriptor(
    string TypeName,
    PropertyKind Kind,
    ScalarConversionKind ScalarKind = ScalarConversionKind.None,
    ScalarConversionKind EnumUnderlyingKind = ScalarConversionKind.None,
    string ScalarTypeName = "",
    bool IsNullableScalar = false,
    bool IsInterface = false,
    ValueDescriptor? Item = null)
{
    public bool IsCollection => Kind is PropertyKind.List or PropertyKind.Array or PropertyKind.Set or PropertyKind.Dictionary;

    public bool IsValueType => Kind is PropertyKind.Scalar or PropertyKind.DateTimeOffset && !IsNullableScalar &&
        ScalarKind is not (ScalarConversionKind.String or ScalarConversionKind.ByteArray or ScalarConversionKind.ObjectId);

    /// <summary>
    /// The entity this value holds, directly or in lists and arrays. Dictionaries hide theirs: they are always read
    /// as documents.
    /// </summary>
    public string? EntityTypeName => Kind switch
    {
        PropertyKind.Entity => TypeName,
        PropertyKind.List or PropertyKind.Array or PropertyKind.Set => Item!.EntityTypeName,
        _ => null
    };
}
