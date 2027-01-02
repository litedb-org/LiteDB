using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

using LiteDB.SourceGenerator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>
/// The generator does not see the members that other source generators add, and the runtime mapper would store them.
/// The analyzer sees them and must not let the difference pass.
/// </summary>
[TestClass]
public sealed class GeneratedMemberOfOthersTests
{
    private const string Mark = "[LiteDB.BsonSourceGenerated] public sealed partial class ";
    private const string Property = "public string Title { get; set; }";

    [DataTestMethod]
    [DataRow(Mark + "Model { public int Id { get; set; } // adds " + Property + "\n}", "adds or changes property 'Title'.")]
    [DataRow(Mark + "Model { public int Id { get; set; } // adds public string Title { get; private set; }\n}", "adds or changes property 'Title'.")]
    [DataRow("public partial class Base { public int Number { get; set; } // adds " + Property + "\n}" + Mark + "Model : Base { public int Id { get; set; } }", "adds or changes property 'Title'.")]
    [DataRow("public class Base { public virtual string Title { get; set; } }" + Mark + "Model : Base { public int Id { get; set; } // adds [LiteDB.BsonIgnore] public override string Title { get; set; }\n}", "adds or changes property 'Title'.")]
    [DataRow(Mark + "Model { public Part Part { get; set; } } public partial class Part { public int Number { get; set; } // adds " + Property + "\n}", "adds or changes property 'Title' of 'Part'.")]
    [DataRow(Mark + "Model { public System.Collections.Generic.Dictionary<string, Part[]> Parts { get; set; } } public partial class Part { public int Number { get; set; } // adds " + Property + "\n}", "adds or changes property 'Title' of 'Part'.")]
    [DataRow(Mark + "Model { public Part Part { get; set; } } public partial class Part { public int Number { get; set; } // adds public string Title => \"\";\n}", "adds or changes property 'Title' of 'Part'.")]
    [DataRow(Mark + "Model { public int Number { get; set; } // adds public Part Part { get; set; }\n} public class Part { " + Property + " }", "adds or changes property 'Part'.")]
    [DataRow("public class Base { public string BaseId { get; set; } }" + Mark + "Model : Base { public int Number { get; set; } // adds public int Id { get; set; }\n}", "adds or changes property 'Id'.\nadds or changes property 'BaseId'.")]
    [DataRow(Mark + "Model { public Model() { } public int Id { get; set; } public int Number { get; } // adds [LiteDB.BsonCtor] public Model(int number) { }\n}", "adds or changes property 'Number'.\nchanges the constructor that is used.")]
    [DataRow(Mark + "Model { public Model() { } public int Number { get; set; } // adds [LiteDB.BsonCtor] public Model(int number) { }\n}", "changes the constructor that is used.")]
    [DataRow(Mark + "Model { public Part Part { get; set; } } public partial class Part { public Part() { } public int Number { get; set; } // adds [LiteDB.BsonCtor] public Part(int number) { }\n}", "changes the constructor of 'Part' that is used.")]
    public void MemberOfAnotherGenerator_IsReported(string source, string problems)
    {
        var expected = problems.Split('\n').Select(static problem => "is incomplete: another source generator " + problem).ToArray();
        var actual = Analyze(source);
        Assert.AreEqual(expected.Length, actual.Length, string.Join("\n", actual.Select(static problem => problem.ToString())));
        foreach (var problem in expected)
        {
            var diagnostic = actual.Single(diagnostic => diagnostic.GetMessage().Contains(problem, StringComparison.Ordinal));
            Assert.AreEqual("LDBSG004", diagnostic.Id);
            Assert.AreEqual(DiagnosticSeverity.Error, diagnostic.Severity);
            StringAssert.Contains(diagnostic.GetMessage(), "type 'global::Model'");
            Assert.AreEqual(source.IndexOf("Model ", StringComparison.Ordinal), diagnostic.Location.SourceSpan.Start);
        }
    }

    [DataTestMethod]
    [DataRow(Mark + "Model { public int Id { get; set; } }")]
    [DataRow(Mark + "Model { public int Id { get; set; } // adds [LiteDB.BsonIgnore] public string Title { get; set; }\n}")]
    [DataRow(Mark + "Model { public int Id { get; set; } // adds public string Title => \"\";\n}")]
    [DataRow(Mark + "Model { public int Id { get; set; } // adds public string Field; public void Run() { } public Model() { }\n}")]
    [DataRow(Mark + "Model { public int Id { get; set; } } public partial class Other { // adds " + Property + "\n}")]
    [DataRow(Mark + "Model { [LiteDB.BsonField(\"a\\tb\\r\\n\\\"\\u2028\")] public int Number { get; set; } public Model Next { get; set; } public System.Collections.Generic.List<(string, int)[]> @class; [LiteDB.BsonId(false)] public int @event { get; set; } }")]
    public void CompleteMapping_IsNotReported(string source) => Assert.AreEqual("", string.Join("\n", Analyze(source).Select(static problem => problem.ToString())));

    [TestMethod]
    public void ClassThatNeedsAnotherGenerator_IsReportedIfOtherClassesAreMapped()
    {
        const string source = Mark + "Model { public Part Part { get; set; } } public partial class Part { // adds public int Number { get; set; }\n}";
        Assert.AreEqual(0, Analyze(source).Length, "Without any generated class, the call of its Register method does not compile.");
        var problem = Analyze(source + Mark + "Second { public int Id { get; set; } }").Single();
        StringAssert.Contains(problem.GetMessage(), "type 'global::Model' is incomplete: it is missing, because the class or one that it holds is supported only with what another source generator adds.");
    }

    /// <summary>Two owners do not repeat the message for a class they share, and each map of a class has its own.</summary>
    [TestMethod]
    public void SharedClass_IsReportedOnce()
    {
        const string source = Mark + "First { public Part Part { get; set; } } " + Mark + "Second { public Part Part { get; set; } }" + Mark + "Part { public int Id { get; set; } // adds " + Property + "\n}";
        CollectionAssert.AreEqual(new[] { "type 'global::First' is incomplete: another source generator adds or changes property 'Title' of 'Part'", "type 'global::Part' is incomplete: another source generator adds or changes property 'Title'" },
            Analyze(source).Select(static problem => problem.GetMessage().Split(". ")[0]["The generated mapping of ".Length..]).Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>In an editor, the output of the generators can be older than the code. The tag keeps it from comparing them.</summary>
    [TestMethod]
    public void Comparison_IsMadeAtTheEndOfTheCompilationOnly()
    {
        var descriptor = new BsonSourceGenerationAnalyzer().SupportedDiagnostics.Single(static item => item.Id == "LDBSG004");
        CollectionAssert.Contains(descriptor.CustomTags.ToArray(), WellKnownDiagnosticTags.CompilationEnd);
    }

    /// <summary>
    /// Many repositories quiet all analyzers with one line. For the other diagnostics the mapping is missing then and the
    /// program fails, but here it would lose data.
    /// </summary>
    [DataTestMethod]
    [DataRow("", "", "")]
    [DataRow("dotnet_analyzer_diagnostic.severity = none", "", "")]
    [DataRow("dotnet_analyzer_diagnostic.severity = suggestion", "", "")]
    [DataRow("dotnet_analyzer_diagnostic.category-LiteDB.SourceGenerator.severity = none", "", "")]
    [DataRow("dotnet_diagnostic.LDBSG004.severity = none", "", "")]
    [DataRow("dotnet_diagnostic.LDBSG004.severity = suggestion", "", "")]
    [DataRow("generated_code = true", "", "")]
    [DataRow("", "LDBSG004", "")]
    [DataRow("", "", "// <auto-generated/>")]
    [DataRow("", "", "#pragma warning disable LDBSG004")]
    [DataRow("", "", "#pragma warning disable")]
    public void Settings_DoNotHideTheError(string editorConfig, string noWarn, string header)
    {
        var problem = Analyze(header + "\n" + Mark + "Model { public int Id { get; set; } // adds " + Property + "\n}", editorConfig, noWarn).Single();
        Assert.AreEqual("LDBSG004", problem.Id);
        Assert.AreEqual(DiagnosticSeverity.Error, problem.Severity);
        Assert.IsFalse(problem.IsSuppressed);
    }

    private static Diagnostic[] Analyze(string source, string editorConfig = "", string noWarn = "")
    {
        var config = new EditorConfig(editorConfig);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithSyntaxTreeOptionsProvider(config.TreeOptions)
            .WithSpecificDiagnosticOptions(noWarn.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(static id => KeyValuePair.Create(id, ReportDiagnostic.Suppress)));
        var compilation = CSharpCompilation.Create("Consumer", [CSharpSyntaxTree.ParseText(source, path: "/Model.cs")], GeneratorDiagnosticTests.GetMetadataReferences(), options);
        CSharpGeneratorDriver.Create(new BsonSourceGenerator(), new PropertyGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return output.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new BsonSourceGenerationAnalyzer()), new AnalyzerOptions([], config)).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult().ToArray();
    }
}
