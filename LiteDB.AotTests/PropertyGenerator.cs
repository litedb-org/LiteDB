using System.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LiteDB.AotTests;

/// <summary>
/// Stands for the source generators of other packages. It adds the member in a comment <c>// adds MEMBER</c> to the
/// partial class around the comment.
/// </summary>
[Generator]
[System.Diagnostics.CodeAnalysis.SuppressMessage("MicrosoftCodeAnalysisCorrectness", "RS1036", Justification = "Tests are not an analyzer project.")]
public sealed class PropertyGenerator : IIncrementalGenerator
{
    private const string Mark = "// adds ";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var members = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is ClassDeclarationSyntax declaration && declaration.DescendantTrivia().Any(IsMark),
            static (syntax, _) => (Class: (ClassDeclarationSyntax)syntax.Node, Type: syntax.SemanticModel.GetDeclaredSymbol(syntax.Node)!));
        context.RegisterSourceOutput(members, static (output, item) =>
        {
            var added = string.Join("\n", item.Class.DescendantTrivia().Where(IsMark).Select(static trivia => trivia.ToString().Substring(Mark.Length)));
            var source = "partial class " + item.Type.Name + " { " + added + " }";
            if (!item.Type.ContainingNamespace.IsGlobalNamespace)
            {
                source = "namespace " + item.Type.ContainingNamespace.ToDisplayString() + " { " + source + " }";
            }

            output.AddSource(item.Type.Name + ".g.cs", source);
        });
    }

    private static bool IsMark(SyntaxTrivia trivia) => trivia.ToString().StartsWith(Mark, System.StringComparison.Ordinal);
}
