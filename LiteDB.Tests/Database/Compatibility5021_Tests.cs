using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace LiteDB.Tests.Database
{
    /// <summary>
    /// File storage and LINQ must answer as the released 5.0.21 did: the same stored records and the same results for
    /// the same converters, attributes and mapper events. Resources/MapperScenarios_5_0_21.md has the origin of the
    /// expected text.
    /// </summary>
    public class Compatibility5021_Tests
    {
        private static readonly Lazy<Dictionary<string, List<string>>> _released = new Lazy<Dictionary<string, List<string>>>(ReadReleased);

        // What this version answers differently on purpose, by section prefix and line. 5.0.21 threw in all of
        // these cases but the first.
        private static readonly (string Section, string Line, string Now)[] _differences =
        {
            // The converter drops the content of the chunks. 5.0.21 returned an empty file, now the damage is reported.
            ("storage / BsonDocument converter", "OpenRead", "THROWS LiteException"),
            // The converter does not store the number of chunks. Overwriting such a file now works.
            ("storage / file converter", "OpenWrite", "  0"),
            ("documents / enum converter", "enum in typed list", "1"),
            ("documents / EnumAsInteger", "enum in typed list", "1"),
            ("documents", "enum in typed list", "1 2"),
            ("closed expressions", "array IndexOf", "1"),
            ("closed expressions", "list index", "1"),
            ("closed expressions", "captured lambda", "1 2"),
            ("closed expressions", "captured lambda ran", "3")
        };

        public static IEnumerable<object[]> StorageMappers => StorageScenarios5021.Mappers.Select(x => new object[] { x });

        public static IEnumerable<object[]> LinqMappers => LinqScenarios5021.Mappers.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(StorageMappers))]
        public void File_storage_answers_as_5_0_21(string mapper) => Compare("storage / " + mapper + " / ", StorageScenarios5021.Ids.Length);

        [Theory]
        [MemberData(nameof(LinqMappers))]
        public void Linq_on_documents_answers_as_5_0_21(string mapper) => Compare("documents / " + mapper, 1);

        [Fact]
        public void Closed_expressions_answer_as_5_0_21() => Compare("closed expressions", 1);

        /// <summary>
        /// 5.0.21 used the converters of the mapper for the fields of a file record. Files stored that way must stay readable.
        /// </summary>
        [Fact]
        public void Files_stored_by_5_0_21_with_a_converter_are_read_back()
        {
            using var file = new TempFile();
            using (var resource = typeof(Compatibility5021_Tests).Assembly.GetManifestResourceStream("LiteDB.Tests.Resources.FileStorage_5_0_21.zip"))
            using (var archive = new ZipArchive(resource))
            using (var source = archive.GetEntry("files.db").Open())
            using (var target = File.Create(file.Filename))
                source.CopyTo(target);

            foreach (var name in FileScenarios5021.Mappers)
            {
                BsonDocument record;
                using (var plain = new LiteDatabase(file.Filename, new BsonMapper())) record = plain.GetCollection(name).FindAll().Single();

                record["uploadDate"].Type.Should().Be(name == "date_as_text" ? BsonType.String : name == "date_as_ticks" ? BsonType.Int64 : BsonType.DateTime);
                record["filename"].AsString.Should().Be(name == "text_encoded" ? "ENC(private.txt)" : "private.txt");

                using var db = new LiteDatabase(file.Filename, FileScenarios5021.CreateMapper(name));
                var storage = FileScenarios5021.Open(db, name);
                var content = FileScenarios5021.Content(name);
                var stored = storage.FindById("docs/private");

                stored.Filename.Should().Be("private.txt");
                stored.MimeType.Should().Be("text/plain");
                stored.Length.Should().Be(content.Length);
                stored.UploadDate.ToUniversalTime().Year.Should().Be(2026);
                stored.Metadata["owner"].AsString.Should().Be("ada");
                storage.FindAll().Should().ContainSingle();

                using var downloaded = new MemoryStream();
                storage.Download("docs/private", downloaded);
                downloaded.ToArray().Should().Equal(content);

                // written again by this version and read back
                storage.Upload("docs/private", "changed.txt", new MemoryStream(content, 0, 10));
                storage.OpenRead("docs/private").Length.Should().Be(10);
                storage.FindById("docs/private").Filename.Should().Be("changed.txt");
            }
        }

        private static void Compare(string prefix, int count)
        {
            var sections = MapperScenarios5021.All().Where(x => x.Key.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            sections.Should().HaveCount(count);

            var differences = new List<string>();
            foreach (var section in sections)
            {
                var expected = _released.Value[section.Key].Select(x => Expected(section.Key, x)).ToArray();
                var actual = section.Value().ToArray();

                for (var i = 0; i < Math.Max(expected.Length, actual.Length); i++)
                {
                    var before = i < expected.Length ? expected[i] : "(nothing)";
                    var now = i < actual.Length ? actual[i] : "(nothing)";
                    if (before != now) differences.Add($"{section.Key}{Environment.NewLine}  expected {before}{Environment.NewLine}  actual   {now}");
                }
            }

            string.Join(Environment.NewLine, differences).Should().BeEmpty();
        }

        private static string Expected(string section, string line)
        {
#if NET
            // Without a JIT only the expression interpreter is left, and it cannot call a method with span parameters
            // (docs/AOT.md, limit 9). Since C# 14 the call binds to one.
            var name = line.Split(':')[0];
            if (!System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported && section == "closed expressions")
            {
                // The value itself is compared: only a document that needs it is refused.
                if (name == "array SequenceEqual") return name + ": THROWS LiteException";
                if (name == "array Contains in a call") return name + ": THROWS NotSupportedException";
            }
#endif
            foreach (var difference in _differences)
            {
                if (section.StartsWith(difference.Section, StringComparison.Ordinal) && line.StartsWith(difference.Line + ": ", StringComparison.Ordinal))
                    return difference.Line + ": " + difference.Now;
            }

            return line;
        }

        private static Dictionary<string, List<string>> ReadReleased()
        {
            var sections = new Dictionary<string, List<string>>();
            using (var resource = typeof(Compatibility5021_Tests).Assembly.GetManifestResourceStream("LiteDB.Tests.Resources.MapperScenarios_5_0_21.zip"))
            using (var archive = new ZipArchive(resource))
            using (var reader = new StreamReader(archive.GetEntry("scenarios.txt").Open()))
            {
                List<string> section = null;
                for (var line = reader.ReadLine(); line != null; line = reader.ReadLine())
                {
                    if (line.StartsWith("## ", StringComparison.Ordinal)) sections.Add(line.Substring(3), section = new List<string>());
                    else section.Add(line);
                }
            }

            return sections;
        }
    }
}
