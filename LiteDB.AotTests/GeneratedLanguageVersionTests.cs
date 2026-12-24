using System;
using System.Collections.Generic;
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
                public Part Main { get; set; }
                public List<Part> Parts { get; set; }
                public Part[][] Matrix { get; set; }
                public float[] Vector { get; set; }
                public List<float[]> Vectors { get; set; }
                public List<Part[]>[] Mixed { get; set; }
                public Dictionary<string, Part> Named { get; set; }
                public IDictionary<string, List<Guid>> Lists { get; set; }
                public IEnumerable<State?> States { get; set; }
                public IReadOnlyList<byte[]> Blobs { get; set; }
                public ISet<string> Set { get; set; }
                public HashSet<int> Numbers { get; set; }
                public List<List<string>> Texts { get; set; }
                public global::GlobalPart Global { get; set; }
        #if NULLABLE
        #nullable enable
                public List<string?>? MaybeTexts { get; set; }
                public string?[] MaybeCodes { get; set; } = new string?[0];
                public Part? MaybePart { get; set; }
                public List<Part?>? MaybeParts { get; set; }
                public Dictionary<string, Part?[]?> MaybeNamed { get; set; } = new Dictionary<string, Part?[]?>();
                public Annotated Required { get; set; } = new Annotated("");
        #if DYNAMIC
                public Dictionary<string, object> WithoutNull { get; set; } = new Dictionary<string, object>();
        #endif
        #nullable disable
        #endif
                public Immutable Immutable { get; set; }
                public PrivateSetters PrivateSetters { get; set; }
        #if RECORDS
                public Position Position { get; set; }
                public InitOnly InitOnly { get; set; }
        #endif
        #if REQUIRED
                public Demanding Demanding { get; set; }
                public Satisfied Satisfied { get; set; }
        #endif
        #if DYNAMIC
                [BsonField("with \"quotes\" and é")]
                public Dictionary<string, object> Dynamic { get; set; }
        #endif
            }

            [BsonSourceGenerated]
            public sealed class Empty
            {
            }

            [BsonSourceGenerated]
            internal sealed class @internal
            {
                public Outer.@class @object { get; set; }
            }

            public class PartBase
            {
                public long PartBaseId { get; set; }
                public virtual string Name { get; set; }
            }

            public class Part : PartBase
            {
                public override string Name { get; set; }
                public Part Next { get; set; }
                public List<Part> Children { get; set; }
                public DateTimeOffset When { get; set; }
                [Obsolete] public State Old { get; set; }
                public int Computed => 1;
                [BsonField("quote\" and é")] public ulong Large { get; set; }
        #if DYNAMIC
                public List<Dictionary<string, object>> Dynamic { get; set; }
        #endif
            }

            [BsonSourceGenerated]
            public sealed class Immutable
            {
                public Immutable(int id, string @class, List<string> tags, Part[] parts, State? state, byte[] blob, Dictionary<string, Part> named)
                {
                    Id = id; this.@class = @class; Tags = tags; Parts = parts; State = state; Blob = blob; Named = named;
                }

                public int Id { get; }
                public string @class { get; }
                public List<string> Tags { get; }
                public Part[] Parts { get; }
                public State? State { get; }
                public byte[] Blob { get; internal set; }
                public Dictionary<string, Part> Named { get; private set; }
            }

            public class PrivateSetters
            {
                private PrivateSetters() { }
                public string @object { get; private set; }
                public List<string> Tags { get; protected set; }
                public string[] Codes { get; private set; }
                [Obsolete] public DateTime? Time { get; private set; }
            }

        #if RECORDS
        #nullable enable
            [BsonSourceGenerated]
            public sealed record Position(int Id, string Name, string? Maybe, List<string?>? Tags, Dictionary<string, Part?> Parts, State State = State.Busy);

            public record InitOnly
            {
                public string Text { get; init; } = "";
                public string? @int { get; init; }
                public IReadOnlyList<Position?> Positions { get; init; } = new Position?[0];
                public string[] Codes { get; init; } = new string[0];
            }
        #nullable disable
        #endif

        #if REQUIRED
        #nullable enable
            [BsonSourceGenerated]
            public sealed class Demanding
            {
                public required int Id { get; set; }
                public required string Text { get; init; }
                [BsonIgnore] public required object Ignored { get; set; }
                public required int Field;
            }

            public class Satisfied
            {
                [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
                public Satisfied(string text) { Text = text; }
                public required string Text { get; init; }
            }
        #nullable disable
        #endif

        #if NULLABLE
        #nullable enable
            [BsonSourceGenerated]
            public sealed class Held
            {
                public Held(int id, string? text, byte[]? blob, ObjectId? oid, List<string>? tags, Held? next) { Text = text; Blob = blob; Oid = oid; Tags = tags; Next = next; }
                public int Id { get; set; }
                public string? Text { get; set; }
                public byte[]? Blob { get; private set; }
                public ObjectId? Oid { get; set; }
                public List<string>? Tags { get; set; }
                public Held? Next { get; set; }
            }
        #nullable disable
        #endif

            /// <summary>These classes have setters that the compiler does not show.</summary>
            [BsonSourceGenerated]
            public sealed class WithHiddenSetters : LiteDB.AotTests.HiddenIdSetterBase
            {
                public WithHiddenSetters(int id) : base(id) { }
                public LiteDB.AotTests.HiddenSetterPart Part { get; set; }
            }

            internal static class Outer
            {
                internal sealed class @class
                {
                    internal @class() { }
                    public int @int { get; set; }
                }
            }

        #if NULLABLE
        #nullable enable
            public sealed class Annotated
            {
                public Annotated() { Text = ""; Items = new List<string>(); }
                internal Annotated(string text) : this() { Text = text; }
                public string Text { get; set; }
                public List<string> Items { get; set; }
                public string? Other { get; set; }
            }
        #nullable disable
        #endif
        }

        public class GlobalPart
        {
            public int Number { get; set; }
        }
        """;

    /// <summary>This class of .NET Framework and netstandard2.0, whose parameters do not accept null.</summary>
    private const string OldComparer = """
        #nullable enable
        namespace System.Collections.Generic
        {
            public abstract class EqualityComparer<T> { public static EqualityComparer<T> Default => throw null!; public abstract bool Equals(T x, T y); }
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
        var symbols = new List<string> { "NULLABLE" };
        if (version >= LanguageVersion.CSharp9) symbols.AddRange(["DYNAMIC", "RECORDS"]);
        if (version >= LanguageVersion.CSharp11) symbols.Add("REQUIRED");
        var parse = new CSharpParseOptions(version, preprocessorSymbols: symbols);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) != "LiteDB.AotTests.dll")
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Consumer", [CSharpSyntaxTree.ParseText(Source, parse), CSharpSyntaxTree.ParseText(OldComparer, parse)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, checkOverflow: true));

        CSharpGeneratorDriver.Create([new BsonSourceGenerator().AsSourceGenerator()], parseOptions: parse)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        Assert.AreEqual(0, diagnostics.Length, string.Join("\n", diagnostics));
        Assert.AreEqual(3, output.SyntaxTrees.Count());
        StringAssert.Contains(output.SyntaxTrees.Last().ToString(), "GeneratedDocumentReader reader");
        StringAssert.Contains(output.SyntaxTrees.Last().ToString(), "typeof(global::Consumer.Everything)");
        var problems = output.GetDiagnostics().Where(problem => problem.Severity >= DiagnosticSeverity.Warning && !problem.Id.StartsWith("CS17", StringComparison.Ordinal) && problem.Id != "CS0436").ToArray();
        Assert.AreEqual(0, problems.Length, string.Join("\n", problems.AsEnumerable()));
    }
}
