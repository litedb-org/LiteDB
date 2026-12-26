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
    [DataRow("public class Base { public virtual string Name { get; set; } = \"\"; } " + Annotated + " : Base { public int Id { get; set; } public override string Name => base.Name; }", "LDBSG002", "property 'Name' overrides a property with a setter but declares only a getter")]
    [DataRow("public class Base { public virtual int A { get; set; } } public class Middle : Base { public override int A => 1; } " + Annotated + " : Middle { public override int A => 2; }", "LDBSG002", "property 'A' overrides a property with a setter")]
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

    /// <summary>A getter that computes its value is still not stored, and an ignored one is never.</summary>
    [DataTestMethod]
    [DataRow("public abstract class Base { public abstract int A { get; } } " + Annotated + " : Base { public int Id { get; set; } public override int A => 1; }")]
    [DataRow("public class Base { public virtual int A { get; set; } } " + Annotated + " : Base { public int Id { get; set; } [BsonIgnore] public override int A => 1; }")]
    [DataRow("public class Base { [BsonIgnore] public virtual int A { get; set; } } " + Annotated + " : Base { public int Id { get; set; } public override int A => 1; }")]
    public void GetterThatStoresNothing_IsAccepted(string source)
    {
        var compilation = Compile(source);
        Assert.AreEqual("", Analyze(compilation));
        AssertCompiles(compilation);
    }

    /// <summary>C# 8 is the default of .NET Core 3 and the first version with nullable annotations.</summary>
    [TestMethod]
    public void GeneratedCode_NeedsNoLaterLanguageThanCSharp8()
    {
        var compilation = Compile("public enum Level { Low } " + Annotated + " { public int Id { get; set; } public string Name { get; set; } = \"\"; public Level Level { get; set; } public long? Maybe { get; set; } public System.Collections.Generic.List<string> Texts { get; set; } = new System.Collections.Generic.List<string>(); public DateTime At { get; set; } }",
            new CSharpParseOptions(LanguageVersion.CSharp8));
        AssertCompiles(compilation);
    }

    private static CSharpCompilation Compile(string source, CSharpParseOptions? options = null) =>
        CSharpCompilation.Create("Consumer", [CSharpSyntaxTree.ParseText("using System; using LiteDB;\n" + source, options, path: "Model.cs")],
            GeneratorDiagnosticTests.GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static void AssertCompiles(CSharpCompilation compilation)
    {
        CSharpGeneratorDriver.Create([new BsonSourceGenerator().AsSourceGenerator()], parseOptions: (CSharpParseOptions)compilation.SyntaxTrees[0].Options).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        Assert.AreEqual(2, output.SyntaxTrees.Count());
        Assert.AreEqual("", string.Join("\n", output.GetDiagnostics().Where(static problem => problem.Severity >= DiagnosticSeverity.Warning)));
    }

    private static string Analyze(CSharpCompilation compilation) => string.Join("\n",
        compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new BsonSourceGenerationAnalyzer())).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(static problem => problem.Id + ": " + problem.GetMessage()));
}
