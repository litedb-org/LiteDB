using System;
using System.IO;
using System.Linq;

using LiteDB.SourceGenerator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>
/// The generated file needs nullable annotations, so C# 8 is the oldest version it supports. The helpers for
/// Dictionary&lt;string, object&gt; members need C# 9.
/// </summary>
[TestClass]
public sealed class GeneratedLanguageVersionTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using LiteDB;

        namespace Consumer
        {
            public enum State { Idle, Busy }

            [BsonSourceGenerated]
            public sealed class Everything
            {
                public int Id { get; set; }
                public bool Flag { get; set; }
                public byte Small { get; set; }
                public char Letter { get; set; }
                public ulong Large { get; set; }
                public float Real { get; set; }
                public decimal Amount { get; set; }
                public string Text { get; set; }
                public byte[] Blob { get; set; }
                public DateTime Time { get; set; }
                public DateTimeOffset? Offset { get; set; }
                public Guid? Key { get; set; }
                public ObjectId Oid { get; set; }
                public State State { get; set; }
                public State? MaybeState { get; set; }
                public List<string> Tags { get; set; }
                public string[] Codes { get; set; }
        #if DYNAMIC
                [BsonField("with \"quotes\" and é")]
                public Dictionary<string, object> Dynamic { get; set; }
        #endif
            }

            [BsonSourceGenerated]
            public sealed class Empty
            {
            }
        }
        """;

    [TestMethod]
    [DataRow(LanguageVersion.CSharp8)]
    [DataRow(LanguageVersion.CSharp9)]
    [DataRow(LanguageVersion.CSharp10)]
    [DataRow(LanguageVersion.CSharp11)]
    [DataRow(LanguageVersion.CSharp12)]
    public void GeneratedCode_CompilesWithoutWarnings(LanguageVersion version)
    {
        var parse = new CSharpParseOptions(version, preprocessorSymbols: version >= LanguageVersion.CSharp9 ? ["DYNAMIC"] : null);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) != "LiteDB.AotTests.dll")
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Consumer", [CSharpSyntaxTree.ParseText(Source, parse)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, checkOverflow: true));

        CSharpGeneratorDriver.Create([new BsonSourceGenerator().AsSourceGenerator()], parseOptions: parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        Assert.AreEqual(0, diagnostics.Length, string.Join("\n", diagnostics));
        Assert.AreEqual(2, output.SyntaxTrees.Count());
        StringAssert.Contains(output.SyntaxTrees.Last().ToString(), "GeneratedDocumentReader reader");
        var problems = output.GetDiagnostics().Where(problem => problem.Severity >= DiagnosticSeverity.Warning && !problem.Id.StartsWith("CS17", StringComparison.Ordinal)).ToArray();
        Assert.AreEqual(0, problems.Length, string.Join("\n", problems.AsEnumerable()));
    }
}
