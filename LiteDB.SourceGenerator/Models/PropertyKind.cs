namespace LiteDB.SourceGenerator.Models;

internal enum PropertyKind
{
    Scalar,

    /// <summary>A member declared as List&lt;string&gt;. Everywhere else such a list is a <see cref="List"/>.</summary>
    StringList,

    /// <summary>A member declared as string[]. Everywhere else such an array is an <see cref="Array"/>.</summary>
    StringArray,
    DynamicDictionary,
    DateTimeOffset,
    NullableDateTimeOffset,

    /// <summary>List&lt;T&gt; and the interfaces that are read as one.</summary>
    List,
    Array,
    Set,

    /// <summary>A dictionary with string keys and values of a known type.</summary>
    Dictionary,

    /// <summary>A class with members of its own.</summary>
    Entity,
    Unsupported
}
