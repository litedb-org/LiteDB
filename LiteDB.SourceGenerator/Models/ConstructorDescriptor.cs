using LiteDB.SourceGenerator.Utilities;

namespace LiteDB.SourceGenerator.Models;

/// <summary>
/// The constructor that creates an entity. <see cref="Parameters"/> has the name of the property whose value each
/// parameter takes. <see cref="UseAccessor"/> is set if C# does not let generated code call it: it is not accessible,
/// or the type has required members that it does not set.
/// </summary>
internal sealed record ConstructorDescriptor(EquatableArray<string> Parameters, bool UseAccessor);
