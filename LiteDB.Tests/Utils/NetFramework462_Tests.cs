#if NET462_SURFACE // LiteDB.Tests.csproj
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Utils
{
    /// <summary>
    /// The netstandard2.0 build runs on .NET Framework 4.6.2, which lacks parts of .NET Standard 2.0. A missing member
    /// compiles and fails only there, with MissingMethodException, when the method that contains the call is first
    /// compiled. A test run on 4.8 cannot show it, so this compares the build with the 4.6.2 reference assemblies.
    /// </summary>
    public class NetFramework462_Tests
    {
        // Supplied with the application: LiteDB's own package dependencies.
        private static readonly string[] _packages = { "System.Buffers", "System.Memory", "System.Runtime.CompilerServices.Unsafe" };

        // Supplied with the application: the SDK adds the assemblies System.Runtime.InteropServices.RuntimeInformation and
        // System.ValueTuple to .NET Framework projects that need .NET Standard 2.0.
        private static readonly string[] _shims =
        {
            "System.Runtime.InteropServices.RuntimeInformation",
            "System.Runtime.InteropServices.OSPlatform",
            "System.Runtime.InteropServices.Architecture",
            "System.Runtime.CompilerServices.TupleElementNamesAttribute",
            "System.ValueTuple"
        };

        private static readonly string[] _unreachable =
        {
            // Only called on a runtime without dynamic code, which .NET Framework never is.
            "BsonExpressionCompiler.CompileSingleArgument -> System.Linq.Expressions.Expression`1.Compile(System.Boolean)"
        };

        [Fact]
        public void Netstandard_build_uses_only_what_NET_Framework_4_6_2_has()
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "net462-surface");
            var framework = new Surface(Directory.GetFiles(Path.Combine(directory, "reference"), "*.dll"));

            // Guards against a comparison that finds nothing because it compares nothing.
            framework.Has("System.Linq.Enumerable", "Concat(System.Collections.Generic.IEnumerable`1<!!0>,System.Collections.Generic.IEnumerable`1<!!0>)").Should().BeTrue();
            framework.Has("System.Linq.Enumerable", "Prepend(System.Collections.Generic.IEnumerable`1<!!0>,!!0)").Should().BeFalse();

            var missing = Missing(Path.Combine(directory, "LiteDB.dll"), framework).ToArray();
            string.Join(Environment.NewLine, missing.Except(_unreachable)).Should().BeEmpty();
            missing.Should().Contain(_unreachable, "an entry without a call must be removed");
        }

        private static IEnumerable<string> Missing(string assembly, Surface framework)
        {
            using var file = new PEReader(File.OpenRead(assembly));
            var metadata = file.GetMetadataReader();
            var names = new TypeNames();
            var missing = new Dictionary<int, string>();

            foreach (var handle in metadata.MemberReferences)
            {
                var member = metadata.GetMemberReference(handle);
                var type = DeclaringType(metadata, member.Parent, names);
                if (type.IsNil || IsSupplied(metadata, type)) continue;

                var typeName = names.GetTypeFromReference(metadata, type, 0);
                var signature = names.Describe(metadata, member);
                if (!framework.Has(typeName, signature)) missing[MetadataTokens.GetToken(handle)] = typeName + "." + signature;
            }

            foreach (var handle in metadata.TypeReferences)
            {
                if (!IsSupplied(metadata, handle) && !framework.HasType(names.GetTypeFromReference(metadata, handle, 0)))
                    yield return "type " + names.GetTypeFromReference(metadata, handle, 0);
            }

            // Name the caller: that is what has to change.
            foreach (var type in metadata.TypeDefinitions.Select(metadata.GetTypeDefinition))
            foreach (var method in type.GetMethods().Select(metadata.GetMethodDefinition).Where(x => x.RelativeVirtualAddress != 0))
            {
                var code = file.GetMethodBody(method.RelativeVirtualAddress).GetILContent();
                foreach (var token in MethodSpecsAndMembers(metadata, code).Where(missing.ContainsKey).Distinct())
                    yield return $"{metadata.GetString(type.Name)}.{metadata.GetString(method.Name)} -> {missing[token]}";
            }
        }

        // Reads every position as a possible token instead of decoding instructions. Only tokens of members that are
        // missing are looked at, so a chance match is as unlikely as it is harmless: it names one caller too many.
        private static IEnumerable<int> MethodSpecsAndMembers(MetadataReader metadata, ImmutableArray<byte> code)
        {
            for (var i = 0; i + 4 <= code.Length; i++)
            {
                var token = code[i] | code[i + 1] << 8 | code[i + 2] << 16 | code[i + 3] << 24;
                var row = token & 0xFFFFFF;
                if (token >> 24 == 0x0A) yield return token;
                if (token >> 24 == 0x2B && row > 0 && row <= metadata.GetTableRowCount(TableIndex.MethodSpec))
                {
                    var method = metadata.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row)).Method;
                    yield return MetadataTokens.GetToken(method);
                }
            }
        }

        private static TypeReferenceHandle DeclaringType(MetadataReader metadata, EntityHandle parent, TypeNames names)
        {
            if (parent.Kind == HandleKind.TypeReference) return (TypeReferenceHandle)parent;
            if (parent.Kind != HandleKind.TypeSpecification) return default;

            var generic = metadata.GetTypeSpecification((TypeSpecificationHandle)parent).DecodeSignature(names, null).Split('<')[0];
            return metadata.TypeReferences.FirstOrDefault(x => names.GetTypeFromReference(metadata, x, 0) == generic);
        }

        private static bool IsSupplied(MetadataReader metadata, TypeReferenceHandle type)
        {
            var scope = metadata.GetTypeReference(type).ResolutionScope;
            if (scope.Kind == HandleKind.TypeReference) return IsSupplied(metadata, (TypeReferenceHandle)scope);

            return _packages.Contains(metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)scope).Name)) ||
                _shims.Contains(new TypeNames().GetTypeFromReference(metadata, type, 0).Split('`')[0]);
        }

        /// <summary>
        /// The types and members of a set of reference assemblies, by name.
        /// </summary>
        private sealed class Surface
        {
            private readonly Dictionary<string, (string Base, HashSet<string> Members)> _types = new Dictionary<string, (string, HashSet<string>)>();

            public Surface(IEnumerable<string> assemblies)
            {
                foreach (var path in assemblies)
                {
                    using var file = new PEReader(File.OpenRead(path));
                    var metadata = file.GetMetadataReader();
                    var names = new TypeNames();

                    foreach (var handle in metadata.TypeDefinitions)
                    {
                        var type = metadata.GetTypeDefinition(handle);
                        var members = type.GetMethods().Select(metadata.GetMethodDefinition)
                            .Select(x => metadata.GetString(x.Name) + TypeNames.Parameters(x.DecodeSignature(names, null)))
                            .Concat(type.GetFields().Select(metadata.GetFieldDefinition).Select(x => metadata.GetString(x.Name)));

                        _types[names.GetTypeFromDefinition(metadata, handle, 0)] = (BaseName(metadata, type.BaseType, names), new HashSet<string>(members));
                    }
                }
            }

            public bool HasType(string type) => _types.ContainsKey(type);

            public bool Has(string type, string member)
            {
                for (; type != null && _types.TryGetValue(type, out var entry); type = entry.Base)
                {
                    if (entry.Members.Contains(member)) return true;
                }

                return false;
            }

            private static string BaseName(MetadataReader metadata, EntityHandle type, TypeNames names) => type.IsNil ? null :
                type.Kind == HandleKind.TypeReference ? names.GetTypeFromReference(metadata, (TypeReferenceHandle)type, 0) :
                type.Kind == HandleKind.TypeDefinition ? names.GetTypeFromDefinition(metadata, (TypeDefinitionHandle)type, 0) :
                metadata.GetTypeSpecification((TypeSpecificationHandle)type).DecodeSignature(names, null).Split('<')[0];
        }

        /// <summary>
        /// Writes types by full name without their assembly, because .NET Standard and .NET Framework place them differently.
        /// </summary>
        private sealed class TypeNames : ISignatureTypeProvider<string, object>
        {
            public string Describe(MetadataReader metadata, MemberReference member) => metadata.GetString(member.Name) +
                (member.GetKind() == MemberReferenceKind.Field ? "" : Parameters(member.DecodeMethodSignature(this, null)));

            public static string Parameters(MethodSignature<string> signature) => "(" + string.Join(",", signature.ParameterTypes) + ")";

            public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
            {
                var type = metadata.GetTypeReference(handle);
                return type.ResolutionScope.Kind == HandleKind.TypeReference
                    ? GetTypeFromReference(metadata, (TypeReferenceHandle)type.ResolutionScope, 0) + "+" + metadata.GetString(type.Name)
                    : Name(metadata, type.Namespace, type.Name);
            }

            public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
            {
                var type = metadata.GetTypeDefinition(handle);
                return type.GetDeclaringType().IsNil
                    ? Name(metadata, type.Namespace, type.Name)
                    : GetTypeFromDefinition(metadata, type.GetDeclaringType(), 0) + "+" + metadata.GetString(type.Name);
            }

            private static string Name(MetadataReader metadata, StringHandle space, StringHandle name) =>
                space.IsNil ? metadata.GetString(name) : metadata.GetString(space) + "." + metadata.GetString(name);

            public string GetPrimitiveType(PrimitiveTypeCode code) => "System." + code;
            public string GetGenericInstantiation(string type, ImmutableArray<string> arguments) => type + "<" + string.Join(",", arguments) + ">";
            public string GetGenericMethodParameter(object context, int index) => "!!" + index;
            public string GetGenericTypeParameter(object context, int index) => "!" + index;
            public string GetArrayType(string type, ArrayShape shape) => type + "[" + shape.Rank + "]";
            public string GetSZArrayType(string type) => type + "[]";
            public string GetByReferenceType(string type) => type + "&";
            public string GetPointerType(string type) => type + "*";
            public string GetPinnedType(string type) => type;
            public string GetModifiedType(string modifier, string type, bool isRequired) => type;
            public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr" + Parameters(signature);
            public string GetTypeFromSpecification(MetadataReader metadata, object context, TypeSpecificationHandle handle, byte rawTypeKind) =>
                metadata.GetTypeSpecification(handle).DecodeSignature(this, context);
        }
    }
}
#endif
