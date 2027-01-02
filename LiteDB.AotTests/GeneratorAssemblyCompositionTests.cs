using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Runtime.Loader;

using LiteDB.SourceGenerator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests;

[TestClass]
public sealed class GeneratorAssemblyCompositionTests
{
    [TestMethod]
    public void TwoModelLibrariesAndAnApplication_CanEachRegisterMappingsWithoutTypeConflicts()
    {
        var first = Compile("FirstModels", ModelSource("FirstModels"));
        var second = Compile("SecondModels", ModelSource("SecondModels"), first);
        Compile("Application", ModelSource("Application") + """

            public static class Startup
            {
                public static void Register(LiteDB.BsonMapper mapper)
                {
                    FirstModels.Registration.Register(mapper);
                    SecondModels.Registration.Register(mapper);
                    Application.Registration.Register(mapper);
                }
            }
            """, first, second);
    }

    [TestMethod]
    public void TwoAssemblies_CanHoldTheSameNestedTypeOfAThird()
    {
        // The generator does not run for the shared type: only its metadata is there.
        var shared = Compile("Shared", "namespace Shared { public class Place { public string City { get; set; } public Place Next { get; set; } } }", out var sharedImage);
        static string Owner(string name) => $$"""
            namespace {{name}}
            {
                [LiteDB.BsonSourceGenerated]
                public sealed class Owner { public int Id { get; set; } public System.Collections.Generic.List<Shared.Place> Places { get; set; } }

                public static class Registration
                {
                    public static void Register(LiteDB.BsonMapper mapper) => LiteDB.Generated.LiteDbGeneratedMappings.Register(mapper);

                    public static string Run(LiteDB.LiteDatabase database)
                    {
                        var owners = database.GetGeneratedCollection<Owner>("{{name}}");
                        owners.Insert(new Owner { Places = new System.Collections.Generic.List<Shared.Place> { new Shared.Place { City = "{{name}}", Next = new Shared.Place() } } });
                        var owner = System.Linq.Enumerable.Single(owners.FindAll());
                        return owner.Places[0].City + System.Linq.Enumerable.Count(owners.Find(o => o.Places[0].City == "{{name}}"));
                    }
                }
            }
            """;

        Compile("FirstOwners", Owner("FirstOwners"), out var first, shared);
        Compile("SecondOwners", Owner("SecondOwners"), out var second, shared);

        var context = new AssemblyLoadContext(nameof(TwoAssemblies_CanHoldTheSameNestedTypeOfAThird));
        context.LoadFromStream(new MemoryStream(sharedImage));
        var mapper = new BsonMapper();
        var owners = new[] { ("FirstOwners", first), ("SecondOwners", second) }
            .Select(owner => context.LoadFromStream(new MemoryStream(owner.Item2)).GetType(owner.Item1 + ".Registration")!).ToArray();
        foreach (var owner in owners) owner.GetMethod("Register")!.Invoke(null, [mapper]);
        using var database = new LiteDatabase(new MemoryStream(), mapper);
        Assert.AreEqual("FirstOwners1", owners[0].GetMethod("Run")!.Invoke(null, [database]));
        Assert.AreEqual("SecondOwners1", owners[1].GetMethod("Run")!.Invoke(null, [database]));
    }

    private static string ModelSource(string name) => $$"""
        namespace {{name}}
        {
            [LiteDB.BsonSourceGenerated]
            public sealed class Record
            {
                public int Id { get; set; }
            }

            public static class Registration
            {
                public static void Register(LiteDB.BsonMapper mapper)
                {
                    LiteDB.Generated.LiteDbGeneratedMappings.Register(mapper);
                }
            }
        }
        """;

    private static MetadataReference Compile(string assemblyName, string source, params MetadataReference[] libraries) =>
        Compile(assemblyName, source, out _, libraries);

    private static MetadataReference Compile(string assemblyName, string source, out byte[] image, params MetadataReference[] libraries)
    {
        var trustedAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        var references = trustedAssemblies.Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path) != "LiteDB.AotTests.dll")
            .Select(path => MetadataReference.CreateFromFile(path))
            .Concat(libraries)
            .Append(MetadataReference.CreateFromFile(typeof(BsonMapper).Assembly.Location));
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithSpecificDiagnosticOptions(ImmutableDictionary<string, ReportDiagnostic>.Empty.Add("CS0436", ReportDiagnostic.Error));
        var compilation = CSharpCompilation.Create(assemblyName,
            [CSharpSyntaxTree.ParseText(source)], references, options);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new BsonSourceGenerator().AsSourceGenerator());
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);

        Assert.IsFalse(diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error), string.Join("\n", diagnostics));
        using var assembly = new MemoryStream();
        var result = output.Emit(assembly);
        Assert.IsTrue(result.Success, string.Join("\n", result.Diagnostics));
        image = assembly.ToArray();
        return MetadataReference.CreateFromImage(image);
    }
}
