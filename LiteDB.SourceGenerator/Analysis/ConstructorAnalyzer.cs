using System;
using System.Collections.Generic;
using System.Linq;

using LiteDB.SourceGenerator.Models;
using LiteDB.SourceGenerator.Utilities;

using Microsoft.CodeAnalysis;

namespace LiteDB.SourceGenerator.Analysis;

/// <summary>Selects the constructor that BsonMapper.GetTypeCtor selects.</summary>
/// <param name="type">The class to create.</param>
/// <param name="members">The members of the runtime mapper, in its order.</param>
/// <param name="id">The member the runtime mapper takes as the ID.</param>
/// <param name="uses">What generated code can call.</param>
internal sealed class ConstructorAnalyzer(INamedTypeSymbol type, IReadOnlyList<IPropertySymbol> members, IPropertySymbol? id, MemberUseAnalyzer uses)
{
    private const string OverloadResolutionPriority = "System.Runtime.CompilerServices.OverloadResolutionPriorityAttribute";
    private const string SetsRequiredMembers = "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute";

    /// <summary>Describe the constructor and the properties it takes, or return null and why there is none.</summary>
    public ConstructorDescriptor? Select(out IReadOnlyList<IPropertySymbol> bound, out string? reason)
    {
        bound = [];
        reason = null;
        IMethodSymbol? selected = null;
        var constructors = type.InstanceConstructors.Where(constructor => !uses.IsPrivateElsewhere(constructor)).ToArray();
        foreach (var constructor in constructors)
        {
            // The order of the declarations decides. Only public constructors with parameters are candidates, and
            // BsonCtor has an effect on these only.
            if (constructor.DeclaredAccessibility != Accessibility.Public || constructor.Parameters.Length == 0 ||
                Match(constructor) is not { } matched)
            {
                continue;
            }

            var isMarked = MappingAttributes.Has(constructor, MappingAttributes.BsonCtor);
            if (isMarked || selected is null)
            {
                selected = constructor;
                bound = matched;
            }

            if (isMarked)
            {
                return Describe(selected, bound, out reason);
            }
        }

        var parameterless = constructors.FirstOrDefault(static constructor => constructor.Parameters.Length == 0);
        if (parameterless is not null && (parameterless.DeclaredAccessibility == Accessibility.Public || selected is null))
        {
            selected = parameterless;
            bound = [];
        }

        if (selected is not null)
        {
            return Describe(selected, bound, out reason);
        }

        reason = "it has no public parameterless constructor and no public constructor whose parameters all have the name and type of a mapped property";
        return null;
    }

    private ConstructorDescriptor? Describe(IMethodSymbol constructor, IReadOnlyList<IPropertySymbol> bound, out string? reason)
    {
        reason = bound.Distinct(SymbolEqualityComparer.Default).Count() == bound.Count ? null
            : "two parameters of its constructor take the value of the same property";
        var useAccessor = !uses.CanCall(constructor) || HasRequiredMembers() && !MappingAttributes.Has(constructor, SetsRequiredMembers) ||
            type.InstanceConstructors.Any(static other => MappingAttributes.Has(other, OverloadResolutionPriority));
        if (reason is null && useAccessor && !HasUnsafeAccessor(type))
        {
            reason = "generated code cannot call its constructor with C#, because it is not accessible, obsolete or does not set the required members; this needs .NET 8 or later";
        }

        return reason is null
            ? new ConstructorDescriptor(new EquatableArray<string>(bound.Select(static property => property.Name)), useAccessor)
            : null;
    }

    private IReadOnlyList<IPropertySymbol>? Match(IMethodSymbol constructor)
    {
        var result = new List<IPropertySymbol>();
        foreach (var parameter in constructor.Parameters)
        {
            var member = Find(static (property, _) => property.Name) ??
                Find(static (property, id) => SymbolEqualityComparer.Default.Equals(property, id) ? "_id" : MappingAttributes.GetFieldName(property));
            if (parameter.RefKind != RefKind.None || member is null)
            {
                return null;
            }

            result.Add(member);

            IPropertySymbol? Find(Func<IPropertySymbol, IPropertySymbol?, string> name) => members.FirstOrDefault(property =>
                string.Equals(name(property, id), parameter.Name, StringComparison.OrdinalIgnoreCase) && MemberUseAnalyzer.IsSameType(property.Type, parameter.Type));
        }

        return result;
    }

    private bool HasRequiredMembers()
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.GetMembers().Any(static member => member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the runtime the code is compiled for lets it call members that C# does not.</summary>
    public static bool HasUnsafeAccessor(INamedTypeSymbol type)
    {
        while (type.BaseType is { } baseType)
        {
            type = baseType;
        }

        return type.ContainingAssembly.GetTypeByMetadataName("System.Runtime.CompilerServices.UnsafeAccessorAttribute") is not null;
    }
}
