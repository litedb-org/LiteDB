using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// A v4 datafile with duplicate keys must upgrade: the first copy is kept, every other copy is in _rebuild_errors.
    /// The files were written by LiteDB 4.1.4 (see tools/DuplicateKeysFixture and Resources/RegressionFixtures.md).
    /// </summary>
    [Collection(nameof(Issue2823_Tests))]
    [CollectionDefinition(nameof(Issue2823_Tests), DisableParallelization = true)]
    public class Issue2823_Tests
    {
        private const string Password = "v4-secret";

        private static readonly string[] _duplicates =
        {
            ".LastTestplan",
            ".MeasPointChartDisplayLinear",
            ".MeasPointChartSettings",
            ".MeasPointChartShowRawProfile",
            ".MeasPointChartShowSelection"
        };

        [Theory]
        [InlineData("en-US/IgnoreCase")]
        [InlineData("en-US/None")]
        public void Reported_file_keeps_each_id_once_and_reports_every_other_copy(string collation)
        {
            using var file = new V4File("issue2405.db");

            for (var open = 0; open < 2; open++)
            {
                using var db = file.Open(collation: collation);
                var rows = db.GetCollection("ItemInfo").FindAll().ToList();
                var errors = Errors(db);
                errors.Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3, 4, 5);
                errors.Should().OnlyContain(x => x["pageID"].IsNull, "the page of a duplicate is not known");

                rows.Should().HaveCount(26);
                rows.Select(x => x["_id"].AsString).Distinct(StringComparer.Ordinal).Should().HaveCount(26);
                errors.Select(x => x["documentId"].AsString).Should().BeEquivalentTo(_duplicates);
                errors.Should().OnlyContain(x => x["collection"] == "ItemInfo" && x["exception"]["code"] == LiteException.INDEX_DUPLICATE_KEY);

                // only one pair has two contents. 4.1.4 lists the copy with DiagramMargin first and FindById returns it
                const string settings = "<ChartSettings type=\"Tolaris.PlotDiagram.ChartSettings\"><Property name=\"";
                var differing = errors.Single(x => x.ContainsKey("document"));
                differing["documentId"].AsString.Should().Be(".MeasPointChartSettings");
                differing["document"]["_id"].AsString.Should().Be(".MeasPointChartSettings");
                differing["document"]["Value"].AsString.Should().StartWith(settings + "HideXAxisScale");
                rows.Single(x => x["_id"] == ".MeasPointChartSettings")["Value"].AsString.Should().StartWith(settings + "DiagramMargin");
            }

            file.AssertUpgraded();
        }

        [Theory]
        [InlineData("collisions.db", ConnectionType.Direct)]
        [InlineData("collisions.db", ConnectionType.Shared)]
        [InlineData("collisions-encrypted.db", ConnectionType.Direct)]
        [InlineData("collisions-encrypted.db", ConnectionType.Shared)]
        public void Ids_that_differ_in_case_only_keep_the_first_and_report_the_other_with_its_content(string name, ConnectionType connection)
        {
            using var file = new V4File(name);

            for (var open = 0; open < 2; open++)
            {
                using var db = file.Open(connection);
                var rows = db.GetCollection("rows");
                var errors = Errors(db).Where(x => x["collection"] == "rows").ToList();

                rows.FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(new[] { 2, 4, 5 }, "4.1.4 lists the lower case ids first");
                rows.FindById("BIG")["payload"].AsString.Should().Be(new string('l', 20000));

                errors.Select(x => x["documentId"].AsString).Should().BeEquivalentTo("azAZ09", "BIG");
                errors.Select(x => x["keptId"].AsString).Should().BeEquivalentTo("azaz09", "big");
                errors.Select(x => x["document"]["n"].AsInt32).Should().BeEquivalentTo(new[] { 1, 3 });
                errors.Single(x => x["documentId"].AsString == "BIG")["document"]["payload"].AsString.Should().Be(new string('U', 20000));
            }

            file.AssertUpgraded();
        }

        [Fact]
        public void Case_sensitive_collation_keeps_every_document_and_the_unique_index()
        {
            using var file = new V4File("collisions.db");
            using var db = file.Open(collation: "en-US/None");

            db.GetCollection("rows").Count().Should().Be(5);
            db.FileStorage.FindAll().Should().HaveCount(5);
            IsUnique(db, "users", "Email").Should().BeTrue();
            Errors(db).Should().OnlyContain(x => x["collection"] == "tagged", "v5 has no unique index with several keys per document");
        }

        [Theory]
        [InlineData("collisions.db")]
        [InlineData("collisions-encrypted.db")]
        public void Duplicate_secondary_keys_drop_no_document_and_make_the_index_ordinary(string name)
        {
            using var file = new V4File(name);

            for (var open = 0; open < 2; open++)
            {
                using var db = file.Open();
                var users = db.GetCollection("users");

                users.FindAll().Select(x => x["Email"].AsString).Should().BeEquivalentTo("Ann@example.org", "ann@example.org", "bob@example.org");
                users.Query().Where("Email = 'ANN@example.org'").GetPlan()["index"]["name"].AsString.Should().Be("Email");
                users.Find("Email = 'ANN@example.org'").Select(x => x["_id"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2 });
                IsUnique(db, "users", "Email").Should().BeFalse();

                // as for every ordinary index: only the call with a name and an expression leaves it as it is
                users.EnsureIndex("Email", "$.Email", true).Should().BeFalse();
                users.EnsureIndex("Email").Should().BeFalse();
                Action ensure = () => users.EnsureIndex("Email", true);
                ensure.Should().Throw<LiteException>().WithMessage("*not unique*");

                // an index without duplicates stays unique and enforces it
                IsUnique(db, "users", "Code").Should().BeTrue();
                Action duplicate = () => users.Insert(new BsonDocument { ["_id"] = 9, ["Code"] = "A" });
                duplicate.Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);
                users.Count().Should().Be(3);

                db.GetCollection("tagged").Find("Tags ANY = 'y'").Single()["_id"].AsInt32.Should().Be(1);

                var errors = Errors(db).Where(x => x["pageType"] == "Index").ToList();
                errors.Select(x => x["collection"].AsString).Should().BeEquivalentTo("users", "tagged");
                errors.Single(x => x["collection"] == "users")["message"].AsString.Should().Contain("'Email'").And.Contain("1 of its entries").And.Contain("`EnsureIndex` with `unique: true` can fail");
            }
        }

        [Fact]
        public void Stored_files_keep_their_own_chunks_only_and_the_other_file_is_complete_in_the_report()
        {
            using var file = new V4File("collisions.db");

            for (var open = 0; open < 2; open++)
            {
                using var db = file.Open();

                db.FileStorage.FindAll().Select(x => x.Id).Should().BeEquivalentTo("docs/report.txt", "docs/photo.png", "docs/single.bin");
                Download(db, "docs/report.txt").Should().Equal(Content(2, 900_000));
                Download(db, "docs/photo.png").Should().Equal(Content(4, 300_000));
                Download(db, "docs/single.bin").Should().Equal(Content(5, 600_000));
                db.GetCollection("_chunks").Count().Should().Be(4 + 2 + 3);

                Reported(db, "docs/Report.txt").Should().Equal(Content(1, 300_000));
                Reported(db, "docs/PHOTO.png").Should().Equal(Content(3, 900_000), "chunks 2 and 3 have no equal key in the kept file");
                Errors(db).Count(x => x["collection"] == "_files").Should().Be(2);
                Errors(db).Where(x => x["collection"] == "_chunks").Should().HaveCount(2 + 4).And.OnlyContain(x => !x.ContainsKey("keptId"));
            }
        }

        [Theory]
        [InlineData("build")]
        [InlineData("before-source-backup")]
        [InlineData("before-temp-install")]
        public void Failed_upgrade_keeps_the_source_and_can_be_repeated(string stage)
        {
            using var file = new V4File("collisions.db");

            try
            {
#if DEBUG || TESTING
                RebuildService.SimulateInstallFailure = x => { if (x == stage) throw new IOException("injected " + stage); };
                if (stage == "build") RebuildService.SimulateBuildFailure = () => throw new IOException("injected " + stage);
#endif
                file.Invoking(x => x.Open()).Should().Throw<IOException>().WithMessage("injected*");
            }
            finally
            {
#if DEBUG || TESTING
                RebuildService.SimulateInstallFailure = null;
                RebuildService.SimulateBuildFailure = null;
#endif
            }

            file.Files.Should().Equal("data.db");
            file.Read("data.db").Should().Equal(file.Source);

            using (var db = file.Open())
            {
                Errors(db).Should().HaveCount(2 + 2 + 2 + 6);
            }

            file.AssertUpgraded();
        }

        [Theory]
        [InlineData("cut", new[] { 2, 3, 5 }, new[] { 1, 4 })]
        [InlineData("loop", new[] { 2, 3, 5 }, new[] { 1, 4 })]
        [InlineData("address", new[] { 2, 4, 5 }, new[] { 1, 3 })]
        public void Copies_that_a_damaged_index_list_does_not_reach_come_last(string damage, int[] kept, int[] reported)
        {
            using var file = new V4File("collisions.db");

            // an entry is: index of the entry, 17 bytes, key, address of the document, of the previous and of the next entry
            var bytes = file.Source.ToArray();
            int Key(string id) => FindAll(file.Source, id).First(x => bytes[x / 4096 * 4096 + 4] == 3);
            int Index(string id) => Key(id) - 19;
            int Next(string id) => Key(id) + id.Length + 12;

            // the list is azaz09, azAZ09, big, BIG, single
            if (damage == "cut")
            {
                for (var i = 0; i < 4; i++) bytes[Next("azaz09") + i] = 0xff;
            }
            else if (damage == "loop")
            {
                BitConverter.GetBytes(Key("azaz09") / 4096).CopyTo(bytes, Next("azAZ09"));
                Array.Copy(bytes, Index("azaz09"), bytes, Next("azAZ09") + 4, 2);
            }
            else
            {
                Array.Copy(bytes, Index("azaz09"), bytes, Index("single"), 2);
            }

            file.Write(bytes);

            using var db = System.Threading.Tasks.Task.Run(() => file.Open()) is var open && open.Wait(TimeSpan.FromSeconds(60)) ?
                open.Result : throw new TimeoutException("the upgrade follows a loop");

            db.GetCollection("rows").FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(kept);
            Errors(db).Where(x => x["collection"] == "rows" && x.ContainsKey("document")).Select(x => x["document"]["n"].AsInt32)
                .Should().BeEquivalentTo(reported);
        }

        [Fact]
        public void Damaged_key_does_not_take_the_document_of_an_intact_entry()
        {
            using var file = new V4File("collisions.db");

            // the key of the entry for "big" becomes the _id of the next one
            var bytes = file.Source.ToArray();
            var key = FindAll(bytes, "big").First(x => bytes[x / 4096 * 4096 + 4] == 3);
            System.Text.Encoding.ASCII.GetBytes("BIG").CopyTo(bytes, key);
            file.Write(bytes);

            // "big" has no intact entry, so the other copy is kept
            using var db = file.Open();
            db.GetCollection("rows").FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(new[] { 2, 3, 5 });
            Errors(db).Where(x => x["collection"] == "rows" && x.ContainsKey("document")).Select(x => x["document"]["n"].AsInt32)
                .Should().BeEquivalentTo(new[] { 1, 4 });
        }

        [Fact]
        public void Two_damaged_links_lose_no_document()
        {
            using var file = new V4File("collisions.db");

            // behind the key follows the document: its page and its index
            var bytes = file.Source.ToArray();
            int Link(string id) => FindAll(file.Source, id).First(x => file.Source[x / 4096 * 4096 + 4] == 3) + id.Length + 4;
            Array.Copy(file.Source, Link("azAZ09"), bytes, Link("azaz09"), 2);
            Array.Copy(file.Source, Link("single"), bytes, Link("azAZ09"), 2);
            file.Write(bytes);

            using var db = file.Open(collation: "en-US/None");
            db.GetCollection("rows").FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2, 3, 4, 5 });
        }

        [Fact]
        public void Document_is_read_if_only_the_entry_of_another_one_leads_to_it()
        {
            using var file = new V4File("collisions.db");

            // the entry of "single" gets an unreadable key, and that of "azaz09" leads to its document
            var bytes = file.Source.ToArray();
            int Key(string id) => FindAll(file.Source, id).First(x => file.Source[x / 4096 * 4096 + 4] == 3);
            Array.Copy(file.Source, Key("single") + 10, bytes, Key("azaz09") + 10, 2);
            bytes[Key("single") - 1] = 200;
            file.Write(bytes);

            using var db = file.Open(collation: "en-US/None");
            db.GetCollection("rows").FindAll().Select(x => x["n"].AsInt32).Should().BeEquivalentTo(new[] { 1, 2, 3, 4, 5 });
        }

        [Fact]
        public void Dates_that_v3_kept_apart_by_less_than_a_millisecond_are_duplicates()
        {
            // v3 kept the full time in the index, but only milliseconds in the document
            var time = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var builder = new V7Builder();
            var rows = builder.Add("rows", new[] { 0, 0, 1 }.Select((x, i) => new BsonDocument { ["_id"] = time.AddMilliseconds(x), ["n"] = i }).ToArray());
            builder.Build().Set(rows[1].NodePage, rows[1].LinkOffset - 8, (uint)time.Ticks + 1234u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Select(x => x["n"].AsInt32).Should().Equal(0, 2);
            result[Issue2826_Fixture.Errors].Should().ContainSingle().Which["document"]["n"].AsInt32.Should().Be(1);
        }

        [Fact]
        public void Copy_with_a_damaged_id_comes_after_the_intact_document()
        {
            var builder = new V7Builder();
            var rows = builder.Add("rows", Enumerable.Range(1, 5).Select(x => new BsonDocument { ["_id"] = x, ["n"] = x }).ToArray());

            // the document starts with its length and the name of the _id
            builder.Build().Set(rows[1].Page, rows[1].BlockOffset + 8 + 4 + 5, 4u);

            var result = Issue2826_Fixture.UpgradeAny(builder.ToArray());

            result["rows"].Select(x => x["n"].AsInt32).Should().Equal(1, 3, 4, 5);
            result[Issue2826_Fixture.Errors].Where(x => x.ContainsKey("document")).Select(x => x["document"]["n"].AsInt32).Should().Equal(2);
        }

        [Fact]
        public void Rebuild_of_a_v5_file_still_refuses_a_collation_that_makes_ids_equal()
        {
            using var file = new TempFile();
            using var db = new LiteDatabase($"filename={file.Filename};collation=en-US/None");
            db.GetCollection("rows").Insert(new[] { new BsonDocument { ["_id"] = "ana" }, new BsonDocument { ["_id"] = "ANA" } });

            db.Invoking(x => x.Rebuild(new RebuildOptions { Collation = new Collation("en-US/IgnoreCase") }))
                .Should().Throw<LiteException>().Which.ErrorCode.Should().Be(LiteException.INDEX_DUPLICATE_KEY);

            using var reopened = new LiteDatabase($"filename={file.Filename}");
            reopened.GetCollection("rows").Count().Should().Be(2);
            reopened.CollectionExists("_rebuild_errors").Should().BeFalse();
        }

        [Fact]
        public void Copies_that_differ_only_in_the_repeated_hour_are_not_identical()
        {
            var zone = Environment.GetEnvironmentVariable("TZ");
            var early = new DateTime(2020, 11, 1, 5, 30, 0, DateTimeKind.Utc);

            try
            {
                Environment.SetEnvironmentVariable("TZ", "America/New_York");
                TimeZoneInfo.ClearCachedData();

                // Windows ignores the variable: there the test is meaningful in a zone with this repeated hour only
                var reader = new Issue2823_Rebuild_Tests.FakeReader();
                var names = Enumerable.Range(0, 40).Select(x => "a field with a long name " + x).ToList();

                BsonDocument Doc(BsonValue id, DateTime date)
                {
                    var doc = new BsonDocument { ["_id"] = id, ["date"] = date };
                    foreach (var name in names) doc[name] = 1;
                    return doc;
                }

                // "b" follows many documents with the same fields, so it is stored in the compact format
                reader.Collections["rows"] = new[] { early, early.AddHours(1), early }.Select(x => new BsonDocument { ["_id"] = "a", ["date"] = x })
                    .Concat(Enumerable.Range(0, 300).Select(x => Doc(x, early)))
                    .Concat(new[] { early, early.AddHours(1), early }.Select(x => Doc("b", x))).ToList();

                Issue2823_Rebuild_Tests.Rebuild(reader, db =>
                {
                    var errors = Errors(db);
                    errors.Select(x => x["documentId"].AsString).Should().Equal("a", "a", "b", "b");
                    errors.Select(x => x.ContainsKey("document")).Should().Equal(new[] { true, false, true, false }, "one hour is a difference");
                });
            }
            finally
            {
                Environment.SetEnvironmentVariable("TZ", zone);
                TimeZoneInfo.ClearCachedData();
            }
        }

        [Fact]
        public void Existing_report_with_other_ids_takes_the_rows_of_the_upgrade_and_of_later_rebuilds()
        {
            using var file = new V4File("names.db");

            // the file has a collection "-rebuild-errors" with a text as _id
            var bytes = file.Source.ToArray();
            foreach (var position in FindAll(bytes, "-rebuild-errors").ToList()) System.Text.Encoding.ASCII.GetBytes("_rebuild_errors").CopyTo(bytes, position);
            // and one damaged document
            bytes[FindAll(bytes, "sub-key").First(x => bytes[x / 4096 * 4096 + 4] == 4) - 1] = 0x7e;
            file.Write(bytes);

            int count;

            using (var db = file.Open())
            {
                Errors(db).Should().ContainSingle(x => x["_id"] == "_rebuild_errors id");
                Errors(db).Where(x => x["_id"] != "_rebuild_errors id").Should().OnlyContain(x => x["_id"].IsObjectId && x.ContainsKey("buildId"));
                Errors(db).Should().Contain(x => x.ContainsKey("message") && x["message"].AsString.Contains("cannot be read"));
                count = Errors(db).Count;

                for (var rebuild = 1; rebuild <= 2; rebuild++)
                {
                    var options = new RebuildOptions();
                    options.Errors.Add(new FileReaderError { Message = "damage", Exception = new Exception("damage") });
                    db.Rebuild(options);
                    Errors(db).Should().HaveCount(count + rebuild);
                    Errors(db).Count(x => x["message"] == "damage").Should().Be(rebuild);
                }
            }
        }

        private static List<BsonDocument> Errors(ILiteDatabase db) => db.GetCollection("_rebuild_errors").FindAll().ToList();

        internal static IEnumerable<int> FindAll(byte[] bytes, string text)
        {
            var pattern = System.Text.Encoding.ASCII.GetBytes(text);
            for (var i = 0; i <= bytes.Length - pattern.Length; i++)
            {
                var length = 0;
                while (length < pattern.Length && bytes[i + length] == pattern[length]) length++;
                if (length == pattern.Length) yield return i;
            }
        }

        private static bool IsUnique(ILiteDatabase db, string collection, string index) =>
            db.GetCollection("$indexes").FindAll().Single(x => x["collection"] == collection && x["name"] == index)["unique"].AsBoolean;

        // the same content as tools/DuplicateKeysFixture writes
        private static byte[] Content(int seed, int length) => Enumerable.Range(0, length).Select(i => (byte)(seed + i / 1000)).ToArray();

        private static byte[] Download(ILiteDatabase db, string id)
        {
            using var content = new MemoryStream();
            db.FileStorage.Download(id, content);
            return content.ToArray();
        }

        private static byte[] Reported(ILiteDatabase db, string id) => Errors(db)
            .Where(x => x["collection"] == "_chunks" && x["documentId"]["f"].AsString == id)
            .OrderBy(x => x["documentId"]["n"].AsInt32)
            .SelectMany(x => x["document"]["data"].AsBinary).ToArray();

        internal sealed class V4File : IDisposable
        {
            private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-2823-" + Guid.NewGuid().ToString("n"));
            private readonly string _password;

            public V4File(string name)
            {
                Directory.CreateDirectory(_directory);
                _password = name.Contains("encrypted") ? Password : null;

                using (var zip = new ZipArchive(File.OpenRead(ArtifactFixtures.Path(name == "names.db" ? "Names_4_1_4.zip" : "DuplicateKeys_4_1_4.zip")), ZipArchiveMode.Read))
                using (var entry = zip.GetEntry(name).Open())
                using (var target = File.Create(Path.Combine(_directory, "data.db")))
                {
                    entry.CopyTo(target);
                }

                this.Source = this.Read("data.db");
            }

            public byte[] Source { get; }

            // Shared mode keeps its lock file
            public IEnumerable<string> Files => Directory.GetFiles(_directory).Select(Path.GetFileName)
                .Where(x => x != "data.db-lock").OrderBy(x => x, StringComparer.Ordinal);

            public void Write(byte[] content) => File.WriteAllBytes(Path.Combine(_directory, "data.db"), content);

            public byte[] Read(string name) => File.ReadAllBytes(Path.Combine(_directory, name));

            public LiteDatabase Open(ConnectionType connection = ConnectionType.Direct, string collation = "en-US/IgnoreCase") => new LiteDatabase(new ConnectionString
            {
                Filename = Path.Combine(_directory, "data.db"),
                Connection = connection,
                Password = _password,
                Collation = new Collation(collation),
                Upgrade = true
            });

            public void AssertUpgraded()
            {
                this.Files.Should().Equal("data-backup.db", "data.db");
                this.Read("data-backup.db").Should().Equal(this.Source, "the source stays byte for byte as the backup");
            }

            public void Dispose() => Directory.Delete(_directory, true);
        }
    }
}
