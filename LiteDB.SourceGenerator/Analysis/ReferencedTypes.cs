using System.Runtime.CompilerServices;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LiteDB.SourceGenerator.Analysis;

/// <summary>
/// Finds the non-public members of referenced classes, which the compiler does not import but the runtime mapper uses.
/// A reference assembly does not have them. An editor refers to the project, whose classes have all their members.
/// </summary>
internal sealed class ReferencedTypes(Compilation compilation)
{
    // A reference stays the same while its user edits, and the members of its types are only read when needed.
    private static readonly ConditionalWeakTable<PortableExecutableReference, StrongBox<IAssemblySymbol?>> Assemblies = new();

    /// <summary>
    /// The class with all its members, or null if nobody knows them. Its symbols may not belong to the compilation and
    /// then refer to types of other assemblies only by name.
    /// </summary>
    public INamedTypeSymbol? Find(INamedTypeSymbol type) => compilation.GetMetadataReference(type.ContainingAssembly) switch
    {
        PortableExecutableReference reference => Assemblies.GetValue(reference, Import).Value?.GetTypeByMetadataName(GetMetadataName(type.OriginalDefinition)),
        CompilationReference => type,
        _ => null
    };

    private static StrongBox<IAssemblySymbol?> Import(PortableExecutableReference reference)
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithMetadataImportOptions(MetadataImportOptions.All);
        var assembly = CSharpCompilation.Create("AllMembers", references: [reference], options: options).GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol;
        return new(assembly is null || MappingAttributes.Has(assembly, "System.Runtime.CompilerServices.ReferenceAssemblyAttribute") ? null : assembly);
    }

    private static string GetMetadataName(INamedTypeSymbol type) =>
        type.ContainingType is { } containing ? GetMetadataName(containing) + "+" + type.MetadataName : AddNamespace(type.ContainingNamespace, type.MetadataName);

    private static string AddNamespace(INamespaceSymbol current, string name) =>
        current.IsGlobalNamespace ? name : AddNamespace(current.ContainingNamespace, current.MetadataName + "." + name);
}
