using System.Collections.Immutable;
using System.Linq;

using LiteDB.SourceGenerator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>
/// A class whose generated mapping would differ from the one by reflection gets a diagnostic. What generated mapping does
/// with the other ones is in <see cref="GeneratedMappingParityTests"/>.
/// </summary>
[TestClass]
public sealed class GeneratedModelRuleTests
{
    private const string Annotated = "[BsonSourceGenerated] public sealed class Model";
    private const string Bases = """
        public class Base { public int Number { get; set; } public string Secret { get; set; } = ""; }

        """;

    [DataTestMethod]
    [DataRow(Annotated + " { [BsonId] public int A { get; set; } [BsonId] public int B { get; set; } }", "LDBSG003", "multiple properties are marked with BsonId")]
    [DataRow("public class Person { public int ModelId => 42; } " + Annotated + " : Person { public string Name { get; set; } = \"\"; }", "LDBSG002", "property 'ModelId' must be public, with a public getter and with a setter or a constructor parameter")]
    [DataRow("public class KeyAttribute : BsonIdAttribute { } " + Annotated + " { [Key] public int A { get; set; } }", "LDBSG002", "is marked with 'KeyAttribute', a derived attribute")]
    [DataRow("public class ColumnAttribute : BsonFieldAttribute { public ColumnAttribute() : base(\"x\") { } } " + Annotated + " { [Column] public int A { get; set; } }", "LDBSG002", "is marked with 'ColumnAttribute', a derived attribute")]
    [DataRow("public class LinkAttribute : BsonRefAttribute { } " + Annotated + " { public int Id { get; set; } [Link] public string A { get; set; } = \"\"; }", "LDBSG002", "uses BsonRef")]
    public void UnsupportedModel_GetsADiagnostic(string source, string id, string message)
    {
        var problems = Analyze(Compile(source));
        StringAssert.StartsWith(problems, id);
        StringAssert.Contains(problems, message);
    }

    /// <summary>For generated code the name of a hidden property means the hiding member. Reflection stores the hidden one.</summary>
    [DataTestMethod]
    [DataRow("[BsonIgnore] public new string Secret { get; set; } = \"\";", "property 'Secret' of 'Base' is hidden by a member of 'Model'; mark it with BsonIgnore")]
    [DataRow("[BsonIgnore] public new int Secret { get; set; }", "property 'Secret' of 'Base' is hidden by a member of 'Model'")]
    [DataRow("public new string Secret => \"\";", "property 'Secret' of 'Base' is hidden by a member of 'Model'")]
    [DataRow("public new int Secret;", "property 'Secret' of 'Base' is hidden by a member of 'Model'")]
    [DataRow("public new string Secret() => \"\";", "property 'Secret' of 'Base' is hidden by a member of 'Model'")]
    [DataRow("public new static string Secret = \"\";", "property 'Secret' of 'Base' is hidden by a member of 'Model'")]
    [DataRow("[BsonIgnore] private new string Secret { get; set; } = \"\";", "property 'Secret' of 'Base' is hidden by a member of 'Model'")]
    [DataRow("public new string Secret { get; set; } = \"\";", "multiple mapped properties are named 'Secret'")]
    public void HiddenProperty_IsRefusedUnlessItIsIgnored(string hiding, string message)
    {
        var compilation = Compile(Bases + "[BsonSourceGenerated] public sealed class Model : Base { " + hiding + " }");
        StringAssert.Contains(Analyze(compilation), message);

        var ignored = Compile(Bases.Replace("public string", "[BsonIgnore] public string") + "[BsonSourceGenerated] public sealed class Model : Base { " + hiding + " }");
        Assert.AreEqual("", Analyze(ignored));
        AssertCompiles(ignored);
    }

    private static CSharpCompilation Compile(string source) =>
        CSharpCompilation.Create("Consumer", [CSharpSyntaxTree.ParseText("using System; using LiteDB;\n" + source, path: "Model.cs")],
            GeneratorDiagnosticTests.GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static void AssertCompiles(CSharpCompilation compilation)
    {
        CSharpGeneratorDriver.Create(new BsonSourceGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        Assert.AreEqual(2, output.SyntaxTrees.Count());
        Assert.AreEqual("", string.Join("\n", output.GetDiagnostics().Where(static problem => problem.Severity >= DiagnosticSeverity.Warning)));
    }

    private static string Analyze(CSharpCompilation compilation) => string.Join("\n",
        compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new BsonSourceGenerationAnalyzer())).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(static problem => problem.Id + ": " + problem.GetMessage()));
}
