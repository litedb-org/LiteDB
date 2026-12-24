using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

using LiteDB.SourceGenerator;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LiteDB.AotTests
{
    [TestClass]
    public sealed class GeneratorDiagnosticTests
    {
        [TestMethod]
        public void BsonSourceGenerationAnalyzer_AbstractModel_ReportsLdbsg001OnAnnotatedClassIdentifier()
        {
            const string source = """
                using LiteDB;

                namespace ExternalConsumer;

                [BsonSourceGenerated]
                public abstract class InvalidDiagnosticRecord
                {
                    public int Id { get; set; }
                }
                """;

            AssertDiagnostic(
                source,
                "InvalidDiagnosticRecord.cs",
                "LDBSG001",
                "InvalidDiagnosticRecord",
                "non-abstract");
        }

        [TestMethod]
        public void BsonSourceGenerationAnalyzer_UnsealedModel_ReportsLdbsg001OnAnnotatedClassIdentifier()
        {
            const string source = """
                using LiteDB;

                namespace ExternalConsumer;

                [BsonSourceGenerated]
                public class InvalidDiagnosticRecord
                {
                    public int Id { get; set; }
                }
                """;

            AssertDiagnostic(
                source,
                "InvalidDiagnosticRecord.cs",
                "LDBSG001",
                "InvalidDiagnosticRecord",
                "must be sealed");
        }

        [TestMethod]
        public void BsonSourceGenerationAnalyzer_RecordClassWithGetterOnlyId_ReportsLdbsg002OnRecordIdentifier()
        {
            const string source = """
                using LiteDB;

                namespace ExternalConsumer;

                [BsonSourceGenerated]
                public sealed record InvalidRecordDiagnostic
                {
                    public int Id { get; }
                }
                """;

            AssertDiagnostic(
                source,
                "InvalidRecordDiagnostic.cs",
                "LDBSG002",
                "InvalidRecordDiagnostic",
                "with a setter or a constructor parameter");
        }

        [TestMethod]
        public void BsonSourceGenerationAnalyzer_HiddenMappedProperty_ReportsLdbsg003OnAnnotatedClassIdentifier()
        {
            const string source = """
                using LiteDB;

                namespace ExternalConsumer;

                public class HiddenBaseRecord
                {
                    public int Id { get; set; }
                }

                [BsonSourceGenerated]
                public sealed class HiddenDerivedRecord : HiddenBaseRecord
                {
                    public new int Id { get; set; }
                }
                """;

            AssertDiagnostic(
                source,
                "HiddenDerivedRecord.cs",
                "LDBSG003",
                "HiddenDerivedRecord",
                "multiple mapped properties are named");
        }

        [TestMethod]
        public void BsonSourceGenerationAnalyzer_UnsupportedDirectProperty_ReportsLdbsg002OnAnnotatedClassIdentifier()
        {
            const string source = """
                using LiteDB;

                namespace ExternalConsumer;

                [BsonSourceGenerated]
                public sealed class InvalidDirectPropertyRecord
                {
                    public int Id { get; set; }
                    public int[,] UnsupportedValues { get; set; } = new int[0, 0];
                }
                """;

            AssertDiagnostic(
                source,
                "InvalidDirectPropertyRecord.cs",
                "LDBSG002",
                "InvalidDirectPropertyRecord",
                "unsupported type");
        }

        [TestMethod]
        public void BsonSourceGenerationAnalyzer_UnsupportedInheritedProperty_ReportsLdbsg002OnAnnotatedClassIdentifier()
        {
            const string source = """
                using LiteDB;

                namespace ExternalConsumer;

                public class UnsupportedBaseRecord
                {
                    public int[,] UnsupportedValues { get; set; } = new int[0, 0];
                }

                [BsonSourceGenerated]
                public sealed class InvalidInheritedPropertyRecord : UnsupportedBaseRecord
                {
                    public int Id { get; set; }
                }
                """;

            AssertDiagnostic(
                source,
                "InvalidInheritedPropertyRecord.cs",
                "LDBSG002",
                "InvalidInheritedPropertyRecord",
                "unsupported type");
        }

        [TestMethod]
        public void BsonSourceGenerationAnalyzer_PersistedGetterOnlyProperty_ReportsLdbsg002OnAnnotatedClassIdentifier()
        {
            const string source = """
                using LiteDB;

                namespace ExternalConsumer;

                [BsonSourceGenerated]
                public sealed class GetterOnlyPropertyRecord
                {
                    public int Id { get; set; }

                    [BsonField("fingerprint")]
                    public string Fingerprint => Id.ToString();
                }
                """;

            AssertDiagnostic(
                source,
                "GetterOnlyPropertyRecord.cs",
                "LDBSG002",
                "GetterOnlyPropertyRecord",
                "with a setter or a constructor parameter");
        }

        [DataTestMethod]
        [DataRow("duplicate")]
        [DataRow("DUPLICATE")]
        public void BsonSourceGenerationAnalyzer_DuplicateBsonFieldNames_ReportsLdbsg003OnAnnotatedClassIdentifier(string secondName)
        {
            var source = $$"""
                using LiteDB;

                namespace ExternalConsumer;

                [BsonSourceGenerated]
                public sealed class DuplicateFieldRecord
                {
                    public int Id { get; set; }

                    [BsonField("duplicate")]
                    public string First { get; set; } = string.Empty;

                    [BsonField("{{secondName}}")]
                    public string Second { get; set; } = string.Empty;
                }
                """;

            AssertDiagnostic(
                source,
                "DuplicateFieldRecord.cs",
                "LDBSG003",
                "DuplicateFieldRecord",
                "BSON field name");
        }

        [TestMethod]
        public void InheritedGetterOnlyConventionalId_IsRejectedInsteadOfSilentlyDropped()
        {
            const string source = """
                public class Person
                {
                    public int PersonId => 42;
                }
                [LiteDB.BsonSourceGenerated]
                public sealed class Employee : Person
                {
                    public string Name { get; set; }
                }
                """;
            AssertDiagnostic(source, "Employee.cs", "LDBSG002", "Employee", "with a setter or a constructor parameter");
        }

        [TestMethod]
        public void BsonRefOnOtherwiseSupportedProperty_IsRejectedInsteadOfStoredAsPlainValue()
        {
            const string source = """
                [LiteDB.BsonSourceGenerated]
                public sealed class ReferenceRecord
                {
                    public int Id { get; set; }
                    [LiteDB.BsonRef("people")]
                    public string Person { get; set; }
                }
                """;
            AssertDiagnostic(source, "ReferenceRecord.cs", "LDBSG002", "ReferenceRecord", "BsonRef");
        }

        [TestMethod]
        public void BsonSourceGenerator_InvalidModel_DoesNotReportAnalyzerDiagnostics()
        {
            const string source = """
                using LiteDB;

                [BsonSourceGenerated]
                public abstract class InvalidDiagnosticRecord
                {
                    public int Id { get; set; }
                }
                """;

            var sourceTree = CSharpSyntaxTree.ParseText(source, path: "InvalidDiagnosticRecord.cs");
            var compilation = CSharpCompilation.Create(
                assemblyName: "ExternalConsumer",
                syntaxTrees: [sourceTree],
                references: GetMetadataReferences(),
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            GeneratorDriver driver = CSharpGeneratorDriver.Create(new BsonSourceGenerator().AsSourceGenerator());

            driver = driver.RunGenerators(compilation);

            var result = driver.GetRunResult().Results.Single();
            Assert.AreEqual(0, result.GeneratedSources.Length);
            Assert.IsFalse(result.Diagnostics.Any(static diagnostic => diagnostic.Id.StartsWith("LDBSG", StringComparison.Ordinal)));
        }

        /// <summary>Every refused shape has a diagnostic that names the member and says why.</summary>
        [DataTestMethod]
        [DataRow("int[,] Value", "only arrays with one dimension")]
        [DataRow("sbyte[] Value", "use List<sbyte>")]
        [DataRow("List<int[,]> Value", "it contains 'int[*,*]': only arrays with one dimension")]
        [DataRow("IEnumerable<byte> Value", "binary data or text")]
        [DataRow("IList<char> Value", "binary data or text")]
        [DataRow("Dictionary<int, string> Value", "only string keys")]
        [DataRow("IDictionary<string, object> Value", "the type of the instance would have to be stored")]
        [DataRow("SortedDictionary<string, int> Value", "of the collection types")]
        [DataRow("IReadOnlyDictionary<string, int> Value", "of the collection types")]
        [DataRow("Queue<int> Value", "of the collection types")]
        [DataRow("OwnList Value", "of the collection types")]
        [DataRow("object Value", "the type of the instance would have to be stored")]
        [DataRow("List<object> Value", "it contains 'object'")]
        [DataRow("dynamic Value", "it is not a class")]
        [DataRow("IThing Value", "the type of the instance would have to be stored")]
        [DataRow("AbstractThing Value", "the type of the instance would have to be stored")]
        [DataRow("Point Value", "structs are not supported")]
        [DataRow("Point? Value", "structs are not supported")]
        [DataRow("(int, int) Value", "structs are not supported")]
        [DataRow("Generic<int> Value", "only non-generic classes")]
        [DataRow("GenericChild Value", "is generic")]
        [DataRow("Action Value", "only non-generic classes")]
        [DataRow("TimeSpan Value", "structs are not supported")]
        [DataRow("Uri Value", "no public parameterless constructor")]
        [DataRow("Version Value", "nothing could be read back")]
        [DataRow("BsonDocument Value", "of the collection types")]
        [DataRow("BsonValue Value", "BSON values are supported in Dictionary<string, object> only")]
        [DataRow("WithoutConstructor Value", "no public parameterless constructor")]
        [DataRow("WithoutConstructor Value", "no public constructor whose parameters all have the name and type of a mapped property")]
        [DataRow("OtherParameterType Value", "no public constructor whose parameters")]
        [DataRow("NonPublicConstructor Value", "no public constructor whose parameters")]
        [DataRow("IgnoredMember Value", "no public constructor whose parameters")]
        [DataRow("SameMemberTwice Value", "two parameters of its constructor take the value of the same property")]
        [DataRow("WithPrivateGetter Value", "its property 'Text' must have a public getter")]
        [DataRow("WithReference Value", "its property 'Other' uses BsonRef")]
        [DataRow("WithTypeField Value", "its property 'Text' has a name or BSON field name")]
        [DataRow("WithHiddenMember Value", "its property 'Text' has a name or BSON field name")]
        [DataRow("WithFieldsThatDifferInCase Value", "its property 'Second' has a name or BSON field name")]
        [DataRow("Secret Value", "'Consumer.Model.Secret' must be public or internal")]
        [DataRow("List<Outer> Value", "it contains 'Consumer.Outer': its property 'Inner' has an unsupported type 'Consumer.WithPrivateGetter': its property 'Text'")]
        [DataRow("Dictionary<string, Outer[]> Value", "it contains 'Consumer.Outer[]': it contains 'Consumer.Outer': its property 'Inner'")]
        [DataRow("TwoIds Value", "another ID as a nested object")]
        [DataRow("[BsonId] public Fine Value", "is the ID and must be a scalar")]
        [DataRow("[BsonId] public List<int> Value", "is the ID and must be a scalar")]
        public void RefusedShape_ReportsLdbsg002WithTheMemberAndTheReason(string member, string reason)
        {
            var source = $$"""
                #nullable disable
                using System;
                using System.Collections.Generic;
                using LiteDB;

                namespace Consumer
                {
                    [BsonSourceGenerated]
                    public sealed class Model
                    {
                        public int Number { get; set; }
                        {{(member.StartsWith('[') ? member : "public " + member)}} { get; set; }
                        private class Secret { public string Text { get; set; } }
                    }

                    public class Fine { public string Text { get; set; } }
                    public class OwnList : List<int> { }
                    public interface IThing { int Number { get; set; } }
                    public abstract class AbstractThing { public int Number { get; set; } }
                    public struct Point { public int X { get; set; } }
                    public class Generic<T> { public T Item { get; set; } }
                    public class GenericChild : Generic<int> { }
                    public class WithoutConstructor { public WithoutConstructor(int number) { } public string Text { get; set; } }
                    public class OtherParameterType { public OtherParameterType(object text) { } public string Text { get; set; } }
                    public class NonPublicConstructor { [BsonCtor] internal NonPublicConstructor(string text) { } public string Text { get; set; } }
                    public class IgnoredMember { public IgnoredMember(int number) { } [BsonIgnore] public int Number { get; set; } public string Text { get; set; } }
                    public class SameMemberTwice { public SameMemberTwice(string text, string stored) { } [BsonField("stored")] public string Text { get; set; } }
                    public class WithPrivateGetter { public string Text { private get; set; } }
                    public class WithReference { [BsonRef("others")] public Fine Other { get; set; } }
                    public class WithTypeField { [BsonField("_type")] public string Text { get; set; } }
                    public class WithHiddenMember : Fine { public new int Text { get; set; } }
                    public class WithFieldsThatDifferInCase { [BsonField("a")] public string First { get; set; } [BsonField("A")] public string Second { get; set; } }
                    public class Outer { public WithPrivateGetter Inner { get; set; } }
                    public class TwoIdsBase { public int TwoIdsId { get; set; } }
                    [BsonSourceGenerated]
                    public sealed class TwoIds : TwoIdsBase { public string Text { get; set; } }
                }
                """;
            AssertDiagnostic(source, "Model.cs", "LDBSG002", "Model", reason);
            AssertDiagnostic(source, "Model.cs", "LDBSG002", "Model", "property 'Value'");
            Assert.AreEqual(0, Generate(source).Count(text => text.Contains("typeof(global::Consumer.Model)", StringComparison.Ordinal)), "A refused type must not be generated.");
        }

        internal static string[] Generate(string source)
        {
            var compilation = CSharpCompilation.Create("Consumer", [CSharpSyntaxTree.ParseText(source)], GetMetadataReferences(),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            return CSharpGeneratorDriver.Create(new BsonSourceGenerator().AsSourceGenerator()).RunGenerators(compilation)
                .GetRunResult().GeneratedTrees.Select(tree => tree.ToString()).ToArray();
        }

        private static void AssertDiagnostic(
            string source,
            string sourcePath,
            string expectedDiagnosticId,
            string expectedIdentifier,
            string expectedMessageFragment)
        {
            var sourceTree = CSharpSyntaxTree.ParseText(source, path: sourcePath);
            var compilation = CSharpCompilation.Create(
                assemblyName: "ExternalConsumer",
                syntaxTrees: [sourceTree],
                references: GetMetadataReferences(),
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var analyzers = ImmutableArray.Create<DiagnosticAnalyzer>(new BsonSourceGenerationAnalyzer());
            var diagnostics = compilation.WithAnalyzers(analyzers).GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult();
            var diagnostic = diagnostics.Single(item => item.Id == expectedDiagnosticId);
            var expectedStart = source.IndexOf(expectedIdentifier, StringComparison.Ordinal);

            Assert.AreEqual(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.IsFalse(diagnostic.Location.IsInMetadata);
            Assert.AreEqual(sourcePath, diagnostic.Location.GetLineSpan().Path);
            Assert.AreEqual(expectedStart, diagnostic.Location.SourceSpan.Start);
            Assert.AreEqual(expectedIdentifier, source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
            StringAssert.Contains(diagnostic.GetMessage(), expectedMessageFragment);
        }

        internal static MetadataReference[] GetMetadataReferences()
        {
            var trustedPlatformAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
            var runtimeReferences = trustedPlatformAssemblies
                .Split(Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path));
            var liteDbReference = MetadataReference.CreateFromFile(typeof(BsonSourceGeneratedAttribute).Assembly.Location);

            return runtimeReferences.Append(liteDbReference).ToArray();
        }
    }
}
