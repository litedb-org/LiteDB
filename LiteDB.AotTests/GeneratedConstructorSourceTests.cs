using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

using LiteDB.SourceGenerator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using static LiteDB.AotTests.GeneratorIncrementalityAssert;

namespace LiteDB.AotTests;

/// <summary>Constructors and setters that depend on more than the model: another assembly and the target runtime.</summary>
[TestClass]
public sealed class GeneratedConstructorSourceTests
{
    private const string Library = """
        namespace Library
        {
            public class First { public First(string text) { } public First(int number) { } public int Number { get; set; } public string Text { get; set; } }
            public class Second { public Second(long unknown) { } public Second(int number) { } public Second(string text) { } public int Number { get; set; } public string Text { get; set; } }
            public class Marked { public Marked() { } public Marked(string text) { } [LiteDB.BsonCtor] public Marked(int number) { } public int Number { get; set; } public string Text { get; set; } }
            public class Both { public Both(int number) { } public Both() { } public int Number { get; set; } }
            public class Bound { public Bound(string text, int number) { } public int Number { get; init; } public string Text { get; init; } }
            public record Position(int Number, string Text);
            public class Demanding { public required int Number { get; init; } }
        }
        """;

    private const string Owner = """
        [LiteDB.BsonSourceGenerated]
        public sealed class Owner
        {
            public Library.First First { get; set; }
            public Library.Second Second { get; set; }
            public Library.Marked Marked { get; set; }
            public Library.Both Both { get; set; }
            public Library.Bound Bound { get; set; }
            public Library.Position Position { get; set; }
            public Library.Demanding Demanding { get; set; }
        }
        """;

    /// <summary>The smallest core library an analyzer can work with: it has no UnsafeAccessorAttribute.</summary>
    private const string OldCore = """
        namespace System
        {
            public class Object { }
            public class ValueType { }
            public struct Void { }
            public struct Int32 { }
            public class Attribute { }
        }
        namespace LiteDB { public class BsonSourceGeneratedAttribute : System.Attribute { } }

        """;

    [TestMethod]
    public void TypesOfAnotherAssembly_AreCreatedLikeThoseOfTheSame()
    {
        var expected = GeneratorDiagnosticTests.Generate(Library + Owner).Single();
        foreach (var creation in new[]
        {
            "Library.First(argument1!)", "Library.Second(argument0)", "Library.Marked(argument0)", "Library.Both()", "Library.Bound(argument1!, argument0)",
            "Library.Position(argument0, argument1!)", "ConstructNested2()"
        })
        {
            StringAssert.Contains(expected, creation);
        }

        var consumer = Compile("Consumer", Owner, Emit(Library));
        Assert.AreEqual("", Analyze(consumer));
        CSharpGeneratorDriver.Create(new BsonSourceGenerator()).RunGeneratorsAndUpdateCompilation(consumer, out var output, out _);
        Assert.AreEqual(expected, output.SyntaxTrees.Last().ToString());
        Assert.AreEqual("", string.Join("\n", output.GetDiagnostics().Where(problem => problem.Severity == DiagnosticSeverity.Error)));
    }

    /// <summary>The compiler does not show these members, so generated code cannot do what the runtime mapper does with them.</summary>
    [DataTestMethod]
    [DataRow("public int Number { get; private set; } public string Text { get; set; }", "its property 'Number' of 'Library.Part' has a non-public setter in 'Library'")]
    [DataRow("public Part() { } public Part(int number) { } public int Number { get; private set; } public string Text { get; set; }", "or a parameter of the same name and type in the constructor that is used")]
    [DataRow("private Part() { } public string Text { get; set; }", "no public parameterless constructor")]
    [DataRow("internal Part() { } public string Text { get; set; }", "no public parameterless constructor")]
    public void NonPublicMembersOfAnotherAssembly_AreRefused(string members, string reason)
    {
        var library = "namespace Library { public class Part { " + members + " } }";
        const string owner = "[LiteDB.BsonSourceGenerated] public sealed class Owner { public Library.Part Value { get; set; } }";
        Assert.AreEqual("", Analyze(Compile("Consumer", library + owner)));
        StringAssert.Contains(Analyze(Compile("Consumer", owner, Emit(library))), reason);

        // An editor sees the project instead of its assembly, and the private members with it.
        StringAssert.Contains(Analyze(Compile("Consumer", owner, Compile("Library", library).ToMetadataReference())), reason);
    }

    /// <summary>
    /// The constructor receives the value. A setter that the compiler does not show is called all the same, and also one
    /// that may not exist: only the complete assembly tells.
    /// </summary>
    [DataTestMethod]
    [DataRow("public Part(int number, string text) { } public int Number { get; } public string Text { get; }", 0, 2)]
    [DataRow("public Part(int number, string text) { } public int Number { get; private set; } public string Text { get; internal set; }", 2, 2)]
    [DataRow("public Part(int number, string text) { } public int Number { get; private init; } public string Text { get; private protected set; }", 2, 2)]
    [DataRow("public Part(int number, string text) { } public int Number { get; private set; } public string Text => \"\";", 1, 2)]
    [DataRow("public Part(int number, string text) { } public int Number => 1; public string Text { get; set; }", 0, 1)]
    [DataRow("public Part(int number, string text) { } public int Number { get; init; } public string Text { get; protected set; }", 0, 0)]
    public void PropertyOfAnotherAssembly_NeedsNoVisibleSetterIfTheConstructorTakesIt(string members, int hidden, int possible)
    {
        var library = "namespace Library { public class Part { " + members + " } }";
        foreach (var owner in new[]
        {
            "[LiteDB.BsonSourceGenerated] public sealed class Owner { public Library.Part Value { get; set; } }",
            "[LiteDB.BsonSourceGenerated] public sealed class Owner : Library.Part { public Owner(string text, int number) : base(number, text) { } }"
        })
        {
            // An editor sees the project itself, which is as good as the complete assembly.
            var sources = new MetadataReference[] { Emit(library), Emit(library, isReferenceAssembly: true), Compile("Library", library).ToMetadataReference() }.Select(reference =>
            {
                var consumer = Compile("Consumer", owner, reference);
                Assert.AreEqual("", Analyze(consumer));
                CSharpGeneratorDriver.Create(new BsonSourceGenerator()).RunGeneratorsAndUpdateCompilation(consumer, out var output, out _);
                Assert.AreEqual("", string.Join("\n", output.GetDiagnostics().Where(problem => problem.Severity == DiagnosticSeverity.Error)));
                return output.SyntaxTrees.Last().ToString();
            }).ToArray();
            StringAssert.Matches(sources[0], new Regex(@"new global::(Library\.Part|Owner)\(argument\w+!?, argument\w+!?\)"));
            Assert.AreEqual(hidden, Regex.Matches(sources[0], @"static bool Has\w+\(\)").Count);
            Assert.AreEqual(possible, Regex.Matches(sources[1], @"static bool Has\w+\(\)").Count);
            Assert.AreEqual(sources[0], sources[2]);
        }
    }

    /// <summary>
    /// C# gives an error for these constructors and setters, or calls another constructor. An accessor names the one
    /// the runtime mapper uses.
    /// </summary>
    [DataTestMethod]
    [DataRow("public int Id { get; set; }", "", "new global::Model()")]
    [DataRow("public int Id { get; set; }", "public required int Number { get; set; }", "= ConstructExecution0()")]
    [DataRow("public int Id { get; set; }", "public required int Number;", "= ConstructExecution0()")]
    [DataRow("public Model(int id) { } public Model(object id) { } public int Id { get; }", "", "new global::Model(argument0)")]
    [DataRow("public Model(int id) { } [Priority(1)] public Model(object id) { } public int Id { get; }", "", "= ConstructExecution0(argument0)")]
    [DataRow("[Obsolete(\"\", true)] public Model(int id) { } public int Id { get; }", "", "= ConstructExecution0(argument0)")]
    [DataRow("public Model(int id, string text) { } internal Model() { } public int Id { get; set; } [LiteDB.BsonIgnore] public string Text { get; set; }", "", "new global::Model()")]
    [DataRow("public Model(int id) { } internal Model() { } public int Id { get; set; } [LiteDB.BsonIgnore] public string Text { get; set; }", "", "new global::Model(argument0)")]
    [DataRow("public int Id { get; [Obsolete(\"\", true)] set; }", "", "SetExecution0_Id(entity, ")]
    [DataRow("public int Id { get; [Obsolete] set; }", "", "entity.Id = ")]
    public void Creation_UsesAnAccessorWhereCSharpDoesNotCallTheConstructor(string members, string baseMembers, string expected)
    {
        const string priority = """
            using System;
            using Priority = System.Runtime.CompilerServices.OverloadResolutionPriorityAttribute;
            namespace System.Runtime.CompilerServices { internal class OverloadResolutionPriorityAttribute : Attribute { public OverloadResolutionPriorityAttribute(int priority) { } } }

            """;
        var source = priority + "public class Base { " + baseMembers + " } [LiteDB.BsonSourceGenerated] public sealed class Model : Base { " + members + " }";
        Assert.AreEqual("", Analyze(Compile("Consumer", source)));
        CSharpGeneratorDriver.Create(new BsonSourceGenerator()).RunGeneratorsAndUpdateCompilation(Compile("Consumer", source), out var output, out var problems);
        Assert.AreEqual("", string.Join("\n", problems.Concat(output.GetDiagnostics()).Where(problem => problem.Severity == DiagnosticSeverity.Error)));
        StringAssert.Contains(output.SyntaxTrees.Last().ToString(), expected);
    }

    /// <summary>The runtime mapper uses the internal constructor: the ignored member takes the name of the parameter.</summary>
    [TestMethod]
    public void HiddenProperty_IsRefusedBeforeItCanChangeTheConstructor()
    {
        const string models = "public class Base { public int X { get; set; } } public class Value : Base { public Value(int x) { } internal Value() { } [LiteDB.BsonIgnore] public new int X { get; set; } }";
        StringAssert.Contains(Analyze(Compile("Consumer", models + "[LiteDB.BsonSourceGenerated] public sealed class Model { public Value Value { get; set; } }")), "'X' of 'Base' is hidden by a member of 'Value'");
        StringAssert.Contains(Analyze(Compile("Consumer", models.Replace("public class Value", "[LiteDB.BsonSourceGenerated] public sealed class Value"))), "'X' of 'Base' is hidden by a member of 'Value'");
    }

    [DataTestMethod]
    [DataRow("public int Id { get; set; }", "")]
    [DataRow("public Model(int id) { } public int Id { get; }", "")]
    [DataRow("public int Id { get; init; }", "property 'Id' has an init-only, non-public or obsolete setter, which needs .NET 8 or later")]
    [DataRow("public int Id { get; private set; }", "property 'Id' has an init-only, non-public or obsolete setter, which needs .NET 8 or later")]
    [DataRow("private Model() { } public int Id { get; set; }", "generated code cannot call its constructor with C#, because it is not accessible, obsolete or does not set the required members; this needs .NET 8 or later")]
    [DataRow("public required int Id { get; set; }", "generated code cannot call its constructor with C#, because it is not accessible, obsolete or does not set the required members; this needs .NET 8 or later")]
    public void OlderRuntimes_SupportWhatNeedsNoAccessor(string members, string reason)
    {
        foreach (var source in new[]
        {
            "[LiteDB.BsonSourceGenerated] public sealed class Model { " + members + " }",
            "[LiteDB.BsonSourceGenerated] public sealed class Owner { public Model Value { get; set; } } public class Model { " + members + " }"
        })
        {
            var actual = Analyze(CSharpCompilation.Create("Old", [CSharpSyntaxTree.ParseText(OldCore + source)], options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
            if (reason == "") Assert.AreEqual("", actual);
            else StringAssert.Contains(actual, reason);
        }
    }

    /// <summary>There is no way to call the setter, so it must not be passed over in silence if it is known.</summary>
    [DataTestMethod]
    [DataRow("public int Number { get; }", false)]
    [DataRow("public int Number { get; private set; }", true)]
    [DataRow("public int Number { get; internal set; }", true)]
    public void OlderRuntimes_RefuseAHiddenSetterThatIsKnown(string member, bool isHidden)
    {
        var library = "namespace Library { public class Part { public Part(int number) { } " + member + " } }";
        const string owner = "[LiteDB.BsonSourceGenerated] public sealed class Owner { public Library.Part Value { get; set; } } [LiteDB.BsonSourceGenerated] public sealed class Derived : Library.Part { public Derived(int number) : base(number) { } }";
        CSharpCompilation Old(string name, string source, params MetadataReference[] references) =>
            CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        MetadataReference Reference(CSharpCompilation compilation, bool isReferenceAssembly)
        {
            using var stream = new MemoryStream();
            var result = compilation.Emit(stream, options: new EmitOptions(metadataOnly: isReferenceAssembly, includePrivateMembers: !isReferenceAssembly));
            Assert.IsTrue(result.Success, string.Join("\n", result.Diagnostics));
            return MetadataReference.CreateFromImage(stream.ToArray());
        }

        const string emitted = """
            namespace System
            {
                public struct Boolean { }
                public class Enum : ValueType { }
                public enum AttributeTargets { All = 32767 }
                public class AttributeUsageAttribute : Attribute { public AttributeUsageAttribute(AttributeTargets targets) { } public bool AllowMultiple { get; set; } public bool Inherited { get; set; } }
            }
            namespace System.Runtime.CompilerServices { public class CompilerGeneratedAttribute : Attribute { } public class ReferenceAssemblyAttribute : Attribute { } }
            """;
        var core = Reference(Old("Core", OldCore + emitted), isReferenceAssembly: false);
        var complete = Analyze(Old("Consumer", owner, core, Reference(Old("Library", library, core), isReferenceAssembly: false)));
        const string reason = "has a non-public setter in 'Library', which needs .NET 8 or later";
        Assert.AreEqual(isHidden ? 2 : 0, complete.Split(reason).Length - 1, complete);
        if (!isHidden) Assert.AreEqual("", complete);

        // The documented limit: nobody knows whether there is one.
        var consumer = Old("Consumer", owner, core, Reference(Old("Library", library, core), isReferenceAssembly: true));
        Assert.AreEqual("", Analyze(consumer));
        var generated = CSharpGeneratorDriver.Create(new BsonSourceGenerator()).RunGenerators(consumer).GetRunResult().GeneratedTrees.Single().ToString();
        StringAssert.Contains(generated, "new global::Library.Part(argument0)");
        Assert.IsFalse(generated.Contains("UnsafeAccessor", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ChangedConstructor_InvalidatesTheOutputOnlyIfItIsAnother()
    {
        const string original = "[LiteDB.BsonSourceGenerated] public sealed class Model { public Model(int id, string name) { } public int Id { get; init; } public string Name { get; } }";
        var tree = CSharpSyntaxTree.ParseText(original);
        var compilation = CSharpCompilation.Create("Consumer", [tree], GeneratorDiagnosticTests.GetMetadataReferences(), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var driver = CSharpGeneratorDriver.Create([new BsonSourceGenerator().AsSourceGenerator()],
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true)).RunGenerators(compilation);
        GeneratorRunResult Change(string from, string to)
        {
            StringAssert.Contains(original, from);
            return driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, CSharpSyntaxTree.ParseText(original.Replace(from, to)))).GetRunResult().Results.Single();
        }

        var same = Change("{ } public int", "{ System.Console.WriteLine(id); } internal Model() { } public Model(string name, int id) { } public int");
        AssertCacheable(same.TrackedOutputSteps, "SourceOutput");
        AssertNoRoslynObjects(same.TrackedSteps);
        AssertRecomputed(Change("int id, string name", "string name, int id").TrackedOutputSteps, "SourceOutput");
        AssertRecomputed(Change("init;", "set;").TrackedOutputSteps, "SourceOutput");
    }

    private static CSharpCompilation Compile(string name, string source, params MetadataReference[] references) =>
        CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], GeneratorDiagnosticTests.GetMetadataReferences().Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    private static PortableExecutableReference Emit(string source, bool isReferenceAssembly = false)
    {
        using var stream = new MemoryStream();
        var result = Compile("Library", source).Emit(stream, options: new EmitOptions(metadataOnly: isReferenceAssembly, includePrivateMembers: !isReferenceAssembly));
        Assert.IsTrue(result.Success, string.Join("\n", result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static string Analyze(CSharpCompilation compilation) => string.Join("\n",
        compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new BsonSourceGenerationAnalyzer())).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
            .Select(problem => problem.GetMessage()));
}
