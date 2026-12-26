using LiteDB.SourceGenerator.Utilities;

namespace LiteDB.SourceGenerator.Models;

/// <summary>
/// A type with its mapped properties. For an annotated type, <see cref="Nested"/> has every other type its properties
/// can reach, in ordinal order of the names. These types follow the rules of the runtime mapper for nested objects,
/// which differ from those for an annotated type, so an annotated type can be among them, also its own.
/// For an annotated type, <see cref="Warnings"/> has the custom warnings that using all these members gives.
/// </summary>
internal sealed record ModelDescriptor(
    string TypeName,
    EquatableArray<PropertyDescriptor> Properties,
    ConstructorDescriptor Constructor,
    EquatableArray<ModelDescriptor> Nested = default,
    bool IsSealed = true,
    EquatableArray<string> Warnings = default);
