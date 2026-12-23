using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;

using LiteDB.SourceGenerator.Analysis;
using LiteDB.SourceGenerator.Emission;
using LiteDB.SourceGenerator.Models;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace LiteDB.SourceGenerator;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class BsonSourceGenerationAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        GeneratorDiagnostics.SupportedDiagnostics;

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            var markerAttribute = startContext.Compilation.GetTypeByMetadataName(BsonSourceGenerationMetadataNames.Attribute);
            if (markerAttribute is not null)
            {
                var models = new ConcurrentBag<(ModelDescriptor Model, Location? Location)>();
                startContext.RegisterSymbolAction(
                    symbolContext => AnalyzeNamedType(symbolContext, markerAttribute, models),
                    SymbolKind.NamedType);
                startContext.RegisterCompilationEndAction(endContext => FindUnmappedMembers(endContext, models));
            }
        });
    }

    private static void AnalyzeNamedType(SymbolAnalysisContext context, INamedTypeSymbol markerAttributeType, ConcurrentBag<(ModelDescriptor, Location?)> models)
    {
        if (context.Symbol is not INamedTypeSymbol type)
        {
            return;
        }

        var markerAttribute = type.GetAttributes().FirstOrDefault(attribute =>
            SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, markerAttributeType));
        if (markerAttribute is null)
        {
            return;
        }

        var result = BsonModelAnalyzer.Analyze(type, context.Compilation, context.CancellationToken);
        var location = GetIdentifierLocation(type, markerAttribute, context.CancellationToken);
        if (result.Model is { } model)
        {
            models.Add((model, location));
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            GeneratorDiagnostics.GetDescriptor(result.DiagnosticKind),
            location,
            SymbolNameFormatter.GetTypeName(type),
            result.Error));
    }

    /// <summary>
    /// Compare the finished classes with the generated maps. They differ if another source generator adds members, for
    /// example the property for a field with an attribute: generators do not see each other's output.
    /// </summary>
    private static void FindUnmappedMembers(CompilationAnalysisContext context, IEnumerable<(ModelDescriptor Model, Location? Location)> models)
    {
        // Without the generated class, the code that registers it does not compile.
        if (context.Compilation.Assembly.GetTypeByMetadataName(BsonSourceGenerationMetadataNames.GeneratedMappings)?.DeclaringSyntaxReferences.FirstOrDefault() is not { } generated)
        {
            return;
        }

        var mapped = MappedMember.ReadList(generated.SyntaxTree.GetText(context.CancellationToken));
        var types = new HashSet<(string, bool)>(mapped.Select(static member => (member.TypeName, member.IsNested)));
        var reported = new HashSet<(string, bool, string)>();
        foreach (var (model, location) in models.OrderBy(static item => item.Model.TypeName, StringComparer.Ordinal))
        {
            if (!types.Contains((model.TypeName, false)))
            {
                Report("it is missing, because the class or one that it holds is supported only with what another source generator adds");
                continue;
            }

            // A class that is missing is held by a property that is reported.
            var finished = MappedMember.GetAll(model).Where(member => types.Contains((member.TypeName, member.IsNested))).ToArray();
            var finishedTypes = new HashSet<(string, bool)>(finished.Select(static member => (member.TypeName, member.IsNested)));
            foreach (var member in finished.Where(member => !mapped.Contains(member))
                .Concat(mapped.Where(member => finishedTypes.Contains((member.TypeName, member.IsNested)) && !finished.Contains(member))))
            {
                if (reported.Add((member.TypeName, member.IsNested, member.Name)))
                {
                    var owner = member.IsNested ? $" of '{member.TypeName.Replace("global::", "")}'" : "";
                    Report(member.Name == "" ? $"another source generator changes the constructor{owner} that is used" : $"another source generator adds or changes property '{member.Name}'{owner}");
                }
            }

            void Report(string problem) => context.ReportDiagnostic(Diagnostic.Create(
                GeneratorDiagnostics.GetDescriptor(DiagnosticKind.IncompleteMapping),
                location,
                model.TypeName,
                problem + ". This generator cannot see it. Write it in your own code, mark the property with BsonIgnore, or use GetCollection<T> instead of generated mapping"));
        }
    }

    private static Location? GetIdentifierLocation(
        INamedTypeSymbol type,
        AttributeData markerAttribute,
        CancellationToken cancellationToken)
    {
        var attributeSyntax = markerAttribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken);
        var declaration = attributeSyntax?.FirstAncestorOrSelf<TypeDeclarationSyntax>();

        return declaration?.Identifier.GetLocation() ?? type.Locations.FirstOrDefault();
    }
}
