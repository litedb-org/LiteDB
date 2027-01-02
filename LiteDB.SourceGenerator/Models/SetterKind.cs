namespace LiteDB.SourceGenerator.Models;

internal enum SetterKind
{
    None,

    /// <summary>Generated code can assign the property.</summary>
    Direct,

    /// <summary>An init-only or non-public setter, which generated code calls through an UnsafeAccessor method.</summary>
    Accessor,

    /// <summary>
    /// A setter that the compiler does not show, and which a reference assembly may not even mention. Generated code
    /// calls it like <see cref="Accessor"/> and finds out when it runs whether there is one.
    /// </summary>
    Hidden
}
