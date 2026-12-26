using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using LiteDB.SourceGenerator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>Members that generated code cannot use by their name, or only with a warning.</summary>
[TestClass]
public sealed class GeneratedMemberUseTests
{
    private const string Models = """
        #pragma warning disable TRY1
        using System;
        using LiteDB;
        public class Hidden { public int Number { get; set; } public string Secret { get; set; } }
        """;

    /// <summary>
    /// For generated code the name of a hidden property means the hiding member. The runtime mapper uses the hidden one,
    /// unless reflection does not return it either.
    /// </summary>
    [DataTestMethod]
    [DataRow("[BsonIgnore] public new string Secret { get; set; }", true, true)]
    [DataRow("[BsonIgnore] public new int Secret { get; set; }", true, true)]
    [DataRow("[BsonIgnore] public new string Secret => null;", true, true)]
    [DataRow("[BsonIgnore] public new DayOfWeek Secret => DayOfWeek.Monday;", true, true)]
    [DataRow("internal new string Secret { get; set; }", true, true)]
    [DataRow("[BsonIgnore] internal new string Secret { get; set; }", true, true)]
    [DataRow("public new string Secret;", true, true)]
    [DataRow("internal new int Secret;", true, true)]
    [DataRow("public new string Secret { set { } }", true, true)]
    [DataRow("public new static string Secret { get; set; }", true, true)]
    [DataRow("public new string Secret() => null;", true, true)]
    [DataRow("public new class Secret { }", true, true)]
    [DataRow("[BsonIgnore] protected new string Secret { get; set; }", true, true)]
    [DataRow("[BsonIgnore] private new string Secret { get; set; }", true, false)]
    [DataRow("[BsonIgnore] private new int Secret { get; set; }", false, false)]
    [DataRow("private new string Secret;", false, false)]
    [DataRow("protected new string Secret() => null;", false, false)]
    public void HiddenProperty_IsRefusedIfItCouldGetAnotherValue(string hiding, bool isRefusedInTheClass, bool isRefusedInItsBase)
    {
        const string mark = "[BsonSourceGenerated] public sealed ";
        const string owner = mark + "class Model { public Value Value { get; set; } }";
        foreach (var (source, isRefused) in new[]
        {
            ("public class Value : Hidden { " + hiding + " }" + owner, isRefusedInTheClass),
            ("public class Between : Hidden { " + hiding + " } public class Value : Between { }" + owner, isRefusedInItsBase),
            (mark + "class Value : Hidden { " + hiding + " }", isRefusedInTheClass),
            ("public class Between : Hidden { " + hiding + " }" + mark + "class Value : Between { }", isRefusedInItsBase)
        })
        {
            // With an accessor for the setter, generated code would write another member than it reads.
            foreach (var setter in new[] { "set;", "private set;", "init;" })
            {
                var compilation = Compile("Consumer", Models.Replace("string Secret { get; set;", "string Secret { get; " + setter) + source);
                var problems = Analyze(compilation);
                if (!isRefused)
                {
                    Assert.AreEqual("", problems, source);
                    StringAssert.Contains(Generate(compilation), "entity.Secret");
                }
                else if (source.Contains(owner, StringComparison.Ordinal) || hiding.Contains("BsonIgnore", StringComparison.Ordinal))
                {
                    StringAssert.Contains(problems, "property 'Secret' of 'Hidden' is hidden by a member of", source);
                }
                else
                {
                    // Annotated classes have other rules too that refuse some of the hiding members themselves.
                    StringAssert.Contains(problems, "LDBSG002: ", source);
                }
            }
        }
    }

    [TestMethod]
    public void IgnoredOrOverriddenProperty_IsNotHidden()
    {
        const string hiding = "[BsonSourceGenerated] public sealed class Model : Hidden { [BsonIgnore] public new string Secret { get; set; } }";
        StringAssert.Contains(Analyze(Compile("Consumer", Models + hiding)), "property 'Secret' of 'Hidden' is hidden by a member of 'Model'");
        Assert.AreEqual("", Analyze(Compile("Consumer", Models.Replace("public string", "[BsonIgnore] public string") + hiding.Replace("[BsonIgnore] ", ""))));
        Assert.AreEqual("", Analyze(Compile("Consumer", Models.Replace("public string", "public virtual string") + hiding.Replace("new", "override"))));
    }

    /// <summary>The runtime mapper takes such an attribute for the one it derives from.</summary>
    [TestMethod]
    public void DerivedAttributes_CountLikeTheirBases()
    {
        const string attributes = """
            public class SkipAttribute : BsonIgnoreAttribute { }
            public class LinkAttribute : BsonRefAttribute { }
            public class KeyAttribute : BsonIdAttribute { }
            public class ColumnAttribute : BsonFieldAttribute { public ColumnAttribute() : base("other") { } }
            """;
        foreach (var (member, reason) in new[]
        {
            ("[Skip] public int[,] Value { get; set; }", ""),
            ("[Link] public string Value { get; set; }", "uses BsonRef"),
            ("[Key] public string Value { get; set; }", "property 'Value' is marked with 'KeyAttribute', a derived attribute"),
            ("[Column] public string Value { get; set; }", "property 'Value' is marked with 'ColumnAttribute', a derived attribute")
        })
        {
            foreach (var source in new[]
            {
                "[BsonSourceGenerated] public sealed class Model { public int Number { get; set; } " + member + " }",
                "[BsonSourceGenerated] public sealed class Model { public Part Part { get; set; } } public class Part { public int Number { get; set; } " + member + " }"
            })
            {
                var problems = Analyze(Compile("Consumer", Models + attributes + source));
                if (reason == "") Assert.AreEqual("", problems);
                else StringAssert.Contains(problems, reason);
            }
        }
    }

    [DataTestMethod]
    [DataRow("[Obsolete(\"text\", true)] public string Text { get; set; }", "property 'Text' cannot be used: 'Text' is marked as obsolete with an error")]
    [DataRow("public string Text { [Obsolete(\"text\", true)] get; set; }", "property 'Text' cannot be used: 'get_Text' is marked as obsolete with an error")]
    [DataRow("public Gone Text { get; set; }", "'Gone' is marked as obsolete with an error")]
    [DataRow("public System.Collections.Generic.List<GoneKind[]> Text { get; set; }", "'GoneKind' is marked as obsolete with an error")]
    public void MemberThatIsObsoleteWithAnError_IsRefused(string member, string reason)
    {
        const string gone = """
            [Obsolete("text", true)] public class Gone { public int Number { get; set; } }
            [Obsolete("text", true)] public enum GoneKind { None }
            """;
        var root = Models + gone + "[BsonSourceGenerated] public sealed class Model { public int Id { get; set; } " + member + " }";
        StringAssert.Contains(Analyze(Compile("Consumer", root)), reason);
        var nested = root.Replace("[BsonSourceGenerated] public sealed class Model", "public class Value") + "[BsonSourceGenerated] public sealed class Model { public Value Value { get; set; } }";
        StringAssert.Contains(Analyze(Compile("Consumer", nested)), reason);
        StringAssert.Contains(Analyze(Compile("Consumer", Models + gone.Replace("public class Gone", "[BsonSourceGenerated] public sealed class Gone"))), "'Gone' is marked as obsolete with an error");
    }

    /// <summary>These warnings are for the author of the model, who has seen them there.</summary>
    [TestMethod]
    public void MembersWithWarningsOfTheirOwn_CompileWithoutThem()
    {
        const string source = """
            [BsonSourceGenerated]
            public sealed class Model
            {
                public int Id { get; set; }
                [Obsolete("text", DiagnosticId = "OLD2")] public string Text { get; set; }
                public Value Value { get; set; }
                [Obsolete] public string Other { get; [Obsolete("text", DiagnosticId = "OLD3")] set; }
            }
            public class Value
            {
                [System.Diagnostics.CodeAnalysis.Experimental("TRY2")] public Value(int number) { }
                [Obsolete("text", DiagnosticId = "OLD1")] public int Number { get; set; }
                public Trial Trial { get; set; }
            }
            [System.Diagnostics.CodeAnalysis.Experimental("TRY1")] public class Trial { [Obsolete("text", DiagnosticId = "OLD2")] public int Number { get; set; } }
            """;
        var compilation = Compile("Consumer", Models + source);
        Assert.AreEqual("", Analyze(compilation));
        StringAssert.Contains(Generate(compilation), "#pragma warning disable CS0612, CS0618, OLD1, OLD2, OLD3, TRY1, TRY2 // Models");
        StringAssert.Contains(Generate(Compile("Consumer", Models + "[BsonSourceGenerated] public sealed class Model { public int Id { get; set; } }")), "#pragma warning disable CS0612, CS0618 // Models");
    }

    [TestMethod]
    public void ExperimentalAssembly_GivesNoErrorInGeneratedCode()
    {
        const string library = """
            [assembly: System.Diagnostics.CodeAnalysis.Experimental("TRY3")]
            namespace Library { public class Part { public string Text { get; set; } } }
            """;
        const string owner = """
            #pragma warning disable TRY3
            [LiteDB.BsonSourceGenerated] public sealed class Owner { public Library.Part Value { get; set; } }
            """;
        var compilation = Compile("Consumer", owner, Emit(library, isReferenceAssembly: false));
        Assert.AreEqual("", Analyze(compilation));
        StringAssert.Contains(Generate(compilation), "#pragma warning disable CS0612, CS0618, TRY3 // Models");
    }

    /// <summary>
    /// The runtime mapper would use a private accessor, which the compiler does not show. The assembly has it, but not a
    /// reference assembly. An editor sees the project itself and says the same as for the complete assembly.
    /// </summary>
    [DataTestMethod]
    [DataRow("public int Number { get; private set; }", "setter", true)]
    [DataRow("public int Number { get; internal set; }", "setter", true)]
    [DataRow("public int Number { get; private protected set; }", "setter", true)]
    [DataRow("public int Number => 1;", "setter", false)]
    [DataRow("public int Number { get; }", "setter", false)]
    [DataRow("public int Number { private get; set; }", "getter", true)]
    [DataRow("public int Number { internal get; set; }", "getter", true)]
    [DataRow("public int Number { set { } }", "getter", false)]
    [DataRow("[LiteDB.BsonIgnore] public int Number { get; private set; }", "", false)]
    [DataRow("[LiteDB.BsonIgnore] public int Number { private get; set; }", "", false)]
    [DataRow("public int Number { get; set; }", "", false)]
    [DataRow("public int Number { get; init; }", "", false)]
    [DataRow("public int Number { get; protected set; }", "", false)]
    [DataRow("private int Number { get; set; }", "", false)]
    public void PropertyOfAnotherAssembly_IsRefusedIfAnAccessorIsHidden(string member, string missing, bool isHidden)
    {
        var part = "public class Part { public string Text { get; set; } " + member + " }";
        foreach (var isBase in new[] { false, true })
        {
            var (library, owner) = isBase
                ? ("namespace Library.@event { " + part + " }", "[LiteDB.BsonSourceGenerated] public sealed class Owner : Library.@event.Part { }")
                : ("namespace Library.@event { public class Outer { " + part + " } }", "[LiteDB.BsonSourceGenerated] public sealed class Owner { public Library.@event.Outer.Part Value { get; set; } }");
            var found = Analyze(Compile("Consumer", owner, Emit(library, isReferenceAssembly: false)));
            var unknown = Analyze(Compile("Consumer", owner, Emit(library, isReferenceAssembly: true)));
            var editor = Analyze(Compile("Consumer", owner, Compile("Library", library).ToMetadataReference()));
            if (missing == "")
            {
                Assert.AreEqual("", found + unknown + editor);
            }
            else if (missing == "getter" && isBase)
            {
                // An annotated class needs a public getter in any case.
                foreach (var problem in new[] { found, unknown, editor }) StringAssert.Contains(problem, "property 'Number' must be public, with a public getter and with a setter or a constructor parameter of the same name and type (declared in 'Library.@event.Part')");
            }
            else
            {
                if (isHidden) StringAssert.Contains(found, "Part' has a non-public " + missing + " in 'Library', which generated code does not use");
                else Assert.AreEqual("", found);
                StringAssert.Contains(unknown, "Part' has no visible " + missing + ", and the reference to 'Library' does not tell whether it has a non-public one. If you can change that class, mark the property with BsonIgnore or give it a public " + missing);
                if (missing == "setter") Assert.AreEqual(found, editor);
                else Assert.AreEqual(isHidden, editor != "");
            }
        }
    }

    /// <summary>The runtime mapper does not store the property of the base class in these cases, unless the types differ.</summary>
    [DataTestMethod]
    [DataRow("internal new string Secret { get; set; }", true)]
    [DataRow("private new string Secret { get; set; }", true)]
    [DataRow("private protected new string Secret { get; set; }", true)]
    [DataRow("private new string Secret => null;", true)]
    [DataRow("private new object Secret { get; set; }", false)]
    [DataRow("internal static new string Secret { get; set; }", false)]
    [DataRow("private new string Secret;", false)]
    public void HiddenPropertyOfAnotherAssembly_IsRefusedIfTheAssemblyShowsIt(string hiding, bool isRefused)
    {
        const string bases = "namespace Library { public class Base { public string Secret { get; set; } public System.Collections.Generic.Dictionary<string, Kind?[]> Kinds { get; set; } } public enum Kind { None } }";
        const string owner = "[LiteDB.BsonSourceGenerated] public sealed class Owner { public Library.Part Value { get; set; } }";
        foreach (var declaration in new[] { hiding, hiding.Replace("string", "System.Collections.Generic.Dictionary<string, Kind?[]>").Replace("Secret", "Kinds") })
        {
            var library = bases + "namespace Library { public class Part : Base { " + declaration + " } }";
            var problems = Analyze(Compile("Consumer", owner, Emit(library, isReferenceAssembly: false)));
            if (isRefused) StringAssert.Contains(problems, "' of 'Base' is hidden by a member of 'Part'; mark it with BsonIgnore or rename one of the two. If you cannot change these classes, use GetCollection<T>");
            else Assert.AreEqual("", problems);
            Assert.AreEqual(problems, Analyze(Compile("Consumer", owner, Compile("Library", library).ToMetadataReference())));

            // The documented limit: this assembly has no trace of the hiding property.
            Assert.AreEqual("", Analyze(Compile("Consumer", owner, Emit(library, isReferenceAssembly: true))));

            // In a class between the two, a private property does not hide the one of the base class from reflection.
            var between = library.Replace("class Part", "class Between") + "namespace Library { public class Part : Between { } }";
            Assert.AreEqual(isRefused && !declaration.StartsWith("private new", StringComparison.Ordinal), Analyze(Compile("Consumer", owner, Emit(between, isReferenceAssembly: false))) != "");
        }
    }

    private static CSharpCompilation Compile(string name, string source, params MetadataReference[] references) =>
        CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], GeneratorDiagnosticTests.GetMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private static MetadataReference Emit(string library, bool isReferenceAssembly)
    {
        using var stream = new MemoryStream();
        var result = Compile("Library", library).Emit(stream, options: new EmitOptions(metadataOnly: isReferenceAssembly, includePrivateMembers: !isReferenceAssembly));
        Assert.IsTrue(result.Success, string.Join("\n", result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    /// <summary>The generated file, which must compile without a warning.</summary>
    private static string Generate(CSharpCompilation compilation)
    {
        CSharpGeneratorDriver.Create(new BsonSourceGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var generated = output.SyntaxTrees.Last();
        Assert.AreEqual("", string.Join("\n", output.GetDiagnostics()
            .Where(problem => problem.Severity == DiagnosticSeverity.Error || problem.Severity == DiagnosticSeverity.Warning && problem.Location.SourceTree == generated)));
        return generated.ToString();
    }

    private static string Analyze(CSharpCompilation compilation) => string.Join("\n",
        compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new BsonSourceGenerationAnalyzer())).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(problem => problem.Id + ": " + problem.GetMessage()));
}
