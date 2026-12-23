using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

/// <summary>
/// Every call below compiled against the 5.0.21 package. The array, list and collection-expression overloads
/// must not make one of them ambiguous. Compiled here with Roslyn 4.8 as C# 12, the compiler of the .NET 8 SDK
/// and the default language version of a .NET 8 application, which ignores OverloadResolutionPriority.
/// </summary>
[TestClass]
public sealed class RepositoryCallShapeTests
{
    private static readonly string[] Arguments =
    {
        // Collection expressions.
        "<Item>([a, b])", "<Item>([])", "<Item>([.. seq])", "([a])", "([a, b], \"name\")", "<Item>(entities: [a])", "<Base>([a, b])",
        // One entity.
        "(a)", "(a, \"name\")", "(entity: a)", "<Item>(a)", "<Base>(a)", "<object>(a)", "(new { X = 1 })", "(flag ? a : null)",
        "(new BsonDocument())", "(new Dictionary<string, object>())", "((dynamic)a)",
        // Sequences.
        "(arr)", "(list)", "(seq)", "(entities: seq)", "<Item>(arr)", "<Item>(list)", "<Item>(seq)", "<Item>(ilist)",
        "<Item>(new[] { a })", "<Item>(new List<Item> { a })", "<Item>(from x in seq select x)", "<Item>(new HashSet<Item>())",
        "<Item>(new ItemList())", "(new ItemList())", "<Base>(arr)", "<Base>(list)", "<object>(arr)", "<object>(list)", "<object>(null)"
    };

    [TestMethod]
    [DataRow("LiteRepository")]
    [DataRow("ILiteRepository")]
    public void Every_call_shape_5_0_21_compiled_still_compiles_as_CSharp_12(string repository)
    {
        var calls = (from method in new[] { "Insert", "Update", "Upsert" }
                     from argument in Arguments
                     select $"{method}{argument}").ToArray();
        var lines = new List<string>
        {
            "using System; using System.Collections.Generic; using System.Linq; using LiteDB;",
            "public class Base { public int Id { get; set; } } public class Item : Base { } public class ItemList : List<Item> { }",
            $"static class Calls {{ static void All({repository} r, Item a, Item b, Item[] arr, List<Item> list, IEnumerable<Item> seq, IList<Item> ilist, bool flag) {{"
        };
        var first = lines.Count;
        lines.AddRange(calls.Select(call => $"r.{call};"));
        lines.Add("Func<IEnumerable<Item>, string, int> many = r.Insert<Item>; Func<Item, string, BsonValue> one = r.Insert; Func<Item, string, bool> update = r.Update;");
        lines.Add("} }");

        var failures = Compile(string.Join("\n", lines))
            .Select(error => (Line: error.Location.GetLineSpan().StartLinePosition.Line, Text: error.GetMessage()))
            .Select(error => (error.Line >= first && error.Line - first < calls.Length ? calls[error.Line - first] : "setup") + ": " + error.Text)
            .ToArray();

        Assert.AreEqual(0, failures.Length, string.Join("\n", failures));
    }

    [TestMethod]
    public void Collection_expressions_store_every_item()
    {
        using ILiteRepository repository = new LiteRepository(new MemoryStream());
        ShapeItem a = new() { Id = 1 }, b = new() { Id = 2 };

        Assert.AreEqual(2, repository.Insert<ShapeItem>([a, b]));
        Assert.AreEqual(1, repository.Update([a]));
        Assert.AreEqual(1, repository.Upsert<ShapeItem>([.. new[] { a, b }, new() { Id = 3 }]));
        Assert.AreEqual(0, repository.Upsert<ShapeItem>([]));
        Assert.AreEqual(3, repository.Query<ShapeItem>().Count());
    }

    private static IEnumerable<Diagnostic> Compile(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(LiteRepository).Assembly.Location).Distinct().Select(path => MetadataReference.CreateFromFile(path));
        return CSharpCompilation.Create("Shapes", new[] { CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12)) },
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    public sealed class ShapeItem
    {
        public int Id { get; set; }
    }
}
