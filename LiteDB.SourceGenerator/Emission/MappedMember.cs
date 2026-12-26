using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using LiteDB.SourceGenerator.Models;

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace LiteDB.SourceGenerator.Emission;

/// <summary>
/// A property of a generated map, or with an empty name its constructor. A comment at the end of the generated file
/// lists them all: the generator does not see what other generators add to a class, but the analyzer does and compares.
/// </summary>
/// <param name="TypeName">The mapped class.</param>
/// <param name="IsNested">Whether this is the map for the class as part of another one.</param>
/// <param name="Name">The name of the property.</param>
/// <param name="Details">How it is mapped.</param>
internal readonly record struct MappedMember(string TypeName, bool IsNested, string Name, string Details)
{
    private const string Mark = "//\t";

    /// <summary>All members of a model and of the classes it holds.</summary>
    public static IEnumerable<MappedMember> GetAll(ModelDescriptor model) =>
        GetOwn(model, isNested: false).Concat(model.Nested.SelectMany(static nested => GetOwn(nested, isNested: true)));

    public static void AppendList(StringBuilder source, IReadOnlyList<ModelDescriptor> models)
    {
        source.AppendLine().AppendLine("// The mapped members, which the analyzer compares with those of the finished classes.");
        foreach (var member in models.SelectMany(GetAll).Distinct())
        {
            source.Append(Mark).Append(member.TypeName).Append('\t').Append(member.IsNested ? "nested" : "").Append('\t')
                .Append(member.Name).Append('\t').AppendLine(member.Details);
        }
    }

    public static HashSet<MappedMember> ReadList(SourceText source) => new(source.Lines.Select(static line => line.ToString())
        .Where(static line => line.StartsWith(Mark, StringComparison.Ordinal))
        .Select(static line => line.Substring(Mark.Length).Split('\t'))
        .Where(static parts => parts.Length == 4)
        .Select(static parts => new MappedMember(parts[0], parts[1] != "", parts[2], parts[3])));

    private static IEnumerable<MappedMember> GetOwn(ModelDescriptor model, bool isNested)
    {
        yield return new(model.TypeName, isNested, "", string.Join(", ", model.Constructor.Parameters) + (model.Constructor.UseAccessor ? " accessor" : ""));
        foreach (var property in model.Properties)
        {
            yield return new(model.TypeName, isNested, property.Name,
                $"{SymbolDisplay.FormatLiteral(property.FieldName, true)} {property.Value.TypeName} {property.Setter}{(property.IsId ? " id" : "")}{(property.AutoId ? "" : " no-auto-id")}");
        }
    }
}
