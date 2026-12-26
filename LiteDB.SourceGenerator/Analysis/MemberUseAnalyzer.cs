using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace LiteDB.SourceGenerator.Analysis;

/// <summary>Finds what keeps generated code from using a property by its name, and the warnings its use gives.</summary>
/// <param name="compilation">The compilation the generated code belongs to.</param>
internal sealed class MemberUseAnalyzer(Compilation compilation)
{
    private readonly IAssemblySymbol _assembly = compilation.Assembly;
    private readonly ReferencedTypes _references = new(compilation);
    private readonly SortedSet<string> _warnings = new(StringComparer.Ordinal);
    private readonly HashSet<IAssemblySymbol> _assemblies = new(SymbolEqualityComparer.Default);

    /// <summary>The warnings to disable, in addition to those every obsolete member gives.</summary>
    public IEnumerable<string> Warnings => _warnings;

    /// <summary>
    /// Why generated code cannot do with a mapped property what the runtime mapper does, or null. Annotated and nested
    /// types have the same rules.
    /// </summary>
    /// <param name="property">The mapped property.</param>
    /// <param name="type">The mapped class.</param>
    /// <param name="isBound">Whether the constructor takes the value of the property.</param>
    public string? GetMappingError(IPropertySymbol property, INamedTypeSymbol type, bool isBound)
    {
        if (FindHidingMember(property, type) is { } hiding)
        {
            return $"of '{property.ContainingType.Name}' is hidden by a member of '{hiding.ContainingType.Name}'; mark it with BsonIgnore or rename one of the two" +
                (SymbolEqualityComparer.Default.Equals(property.ContainingAssembly, _assembly) ? "" : ". If you cannot change these classes, use GetCollection<T> instead of generated mapping");
        }

        return MappingAttributes.FindDerived(property) is { } attribute
            ? $"is marked with '{attribute.Name}', a derived attribute whose values are not known when the code is compiled"
            : GetHiddenAccessorError(property, isBound);
    }

    /// <summary>Names the class that declares a property, for a message that is given for another class.</summary>
    public static string GetOrigin(IPropertySymbol property, INamedTypeSymbol type) =>
        SymbolEqualityComparer.Default.Equals(property.ContainingType, type) ? "" : $" (declared in '{property.ContainingType.ToDisplayString()}')";

    /// <summary>
    /// Why a property has an accessor that generated code does not see, or can have one, or null. The runtime mapper uses
    /// non-public accessors too, but the compiler does not show the private ones of another assembly. A reference
    /// assembly does not have them. A property whose value the constructor takes needs no visible setter, because
    /// generated code can then call one that may not exist.
    /// </summary>
    public string? GetHiddenAccessorError(IPropertySymbol property, bool isBound)
    {
        if (SymbolEqualityComparer.Default.Equals(property.ContainingAssembly, _assembly))
        {
            return null;
        }

        var missing = property.GetMethod is null || IsPrivateElsewhere(property.GetMethod) ? "getter"
            : !isBound && (property.SetMethod is null || IsPrivateElsewhere(property.SetMethod)) ? "setter" : null;
        if (missing is null)
        {
            return null;
        }

        var problem = $"has no visible {missing}, and the reference to '{property.ContainingAssembly.Name}' does not tell whether it has a non-public one";
        if (HasHiddenAccessor(property, isGetter: missing == "getter") is { } isHidden)
        {
            if (!isHidden)
            {
                return null;
            }

            problem = $"has a non-public {missing} in '{property.ContainingAssembly.Name}', which generated code does not use and the runtime mapper does";
        }

        return $"of '{property.ContainingType.ToDisplayString()}' {problem}. If you can change that class, mark the property with BsonIgnore or give it a public {missing}" +
            (missing == "setter" ? ", an init accessor, or a parameter of the same name and type in the constructor that is used" : "") +
            ". Otherwise use GetCollection<T> instead of generated mapping";
    }

    /// <summary>Whether a property without a visible setter has one in another assembly, or null if nobody knows.</summary>
    public bool? HasHiddenSetter(IPropertySymbol property) =>
        !SymbolEqualityComparer.Default.Equals(property.ContainingAssembly, _assembly) &&
        (property.SetMethod is null || IsPrivateElsewhere(property.SetMethod))
            ? HasHiddenAccessor(property, isGetter: false)
            : false;

    private bool? HasHiddenAccessor(IPropertySymbol property, bool isGetter)
    {
        if (_references.Find(property.ContainingType) is not { } type)
        {
            return null;
        }

        var complete = type.GetMembers(property.Name).OfType<IPropertySymbol>().FirstOrDefault();
        return (isGetter ? complete?.GetMethod : complete?.SetMethod) is not null;
    }

    /// <summary>
    /// Whether a member belongs to another assembly that does not show it. The compiler has such a member only when it
    /// refers to the project of that assembly, as in an editor.
    /// </summary>
    public bool IsPrivateElsewhere(ISymbol member) => !SymbolEqualityComparer.Default.Equals(member.ContainingAssembly, _assembly) &&
        member.DeclaredAccessibility switch
        {
            Accessibility.Private => true,
            Accessibility.Internal or Accessibility.ProtectedAndInternal => !member.ContainingAssembly.GivesAccessTo(_assembly),
            _ => false
        };

    /// <summary>
    /// The member of a more derived class that keeps generated code from using a property of a base class: the name
    /// means that member, or the runtime mapper does not see the property because of it. Reflection hides a property only
    /// behind another one of the same type, but also behind one that generated code cannot access.
    /// </summary>
    private ISymbol? FindHidingMember(IPropertySymbol property, INamedTypeSymbol type)
    {
        for (var current = type; current is not null && !SymbolEqualityComparer.Default.Equals(current, property.ContainingType); current = current.BaseType)
        {
            var isMappedType = SymbolEqualityComparer.Default.Equals(current, type);
            var hiding = current.GetMembers(property.Name).Concat(_references.Find(current)?.GetMembers(property.Name) ?? ImmutableArray<ISymbol>.Empty)
                .FirstOrDefault(member => IsAccessible(member) ||
                    member is IPropertySymbol { IsStatic: false } other && HasSameName(other.Type, property.Type) &&
                    (isMappedType || other.DeclaredAccessibility != Accessibility.Private));
            if (hiding is not null)
            {
                return hiding;
            }
        }

        return null;
    }

    /// <summary>Whether two types are the same at run time, also if only one of them belongs to the compilation.</summary>
    private static bool HasSameName(ITypeSymbol left, ITypeSymbol right) =>
        IsSameType(left, right) || SymbolNameFormatter.GetRuntimeName(left) == SymbolNameFormatter.GetRuntimeName(right);

    /// <summary>Whether two types are the same at run time, where nullable annotations and dynamic do not exist.</summary>
    public static bool IsSameType(ITypeSymbol left, ITypeSymbol right)
    {
        if (SymbolEqualityComparer.Default.Equals(left, right))
        {
            return true;
        }

        return (left, right) switch
        {
            (IArrayTypeSymbol leftArray, IArrayTypeSymbol rightArray) =>
                leftArray.Rank == rightArray.Rank && IsSameType(leftArray.ElementType, rightArray.ElementType),
            (INamedTypeSymbol { IsGenericType: true } leftType, INamedTypeSymbol { IsGenericType: true } rightType) =>
                SymbolEqualityComparer.Default.Equals(leftType.OriginalDefinition, rightType.OriginalDefinition) &&
                leftType.TypeArguments.Zip(rightType.TypeArguments, IsSameType).All(static isSame => isSame),
            _ => IsObject(left) && IsObject(right)
        };

        static bool IsObject(ITypeSymbol type) => type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object;
    }

    /// <summary>Whether generated code can call a constructor or accessor like any other method. Otherwise the runtime can still bind to it.</summary>
    public bool CanCall(IMethodSymbol method) => IsAccessible(method) && GetUseError(method) is null;

    /// <summary>Why a symbol must not be used at all, or null. Remembers the warnings its use gives.</summary>
    public string? GetUseError(ISymbol symbol)
    {
        if (symbol.ContainingAssembly is { } containing && _assemblies.Add(containing))
        {
            AddExperimentalWarnings(containing);
        }

        for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingType)
        {
            foreach (var attribute in current.GetAttributes())
            {
                var name = attribute.AttributeClass?.ToDisplayString();
                if (name == "System.ObsoleteAttribute")
                {
                    if (attribute.ConstructorArguments.Length == 2 && attribute.ConstructorArguments[1].Value is true)
                    {
                        return $"'{current.Name}' is marked as obsolete with an error";
                    }

                    AddWarning(attribute.NamedArguments.FirstOrDefault(static argument => argument.Key == "DiagnosticId").Value);
                }
            }

            AddExperimentalWarnings(current);
        }

        return symbol switch
        {
            IPropertySymbol property => GetUseError(property.Type) ??
                (property.GetMethod is { } getter ? GetUseError(getter) : null),
            IArrayTypeSymbol array => GetUseError(array.ElementType),
            INamedTypeSymbol type => type.TypeArguments.Select(GetUseError).FirstOrDefault(static error => error is not null),
            _ => null
        };
    }

    public bool IsAccessible(ISymbol symbol)
    {
        for (var current = symbol; current is not null and not INamespaceSymbol; current = current.ContainingType)
        {
            var isAccessible = current.DeclaredAccessibility == Accessibility.Public ||
                current.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal &&
                current.ContainingAssembly.GivesAccessTo(_assembly);
            if (!isAccessible)
            {
                return false;
            }
        }

        return true;
    }

    private void AddExperimentalWarnings(ISymbol symbol)
    {
        foreach (var attribute in symbol.GetAttributes())
        {
            if (attribute.ConstructorArguments.Length == 1 && attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.ExperimentalAttribute")
            {
                AddWarning(attribute.ConstructorArguments[0]);
            }
        }
    }

    private void AddWarning(TypedConstant id)
    {
        if (id.Value is string text && SyntaxFacts.IsValidIdentifier(text))
        {
            _warnings.Add(text);
        }
    }
}
