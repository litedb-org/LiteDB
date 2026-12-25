using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Issues
{
    /// <summary>When a rebuild may start, what it may replace, and under which names and settings it keeps the documents.</summary>
    public class Issue2953_Rebuild_Tests
    {
        private const string Rows = DamagedLegacyFile.Rows;
        private const string Others = DamagedLegacyFile.Others;

        [Fact]
        public void A_collection_without_its_name_never_takes_the_name_of_another()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            var taken = "col_" + source.CollectionPageID(Rows);
            RenameInHeader(source, Others, taken.ToUpperInvariant(), source.CollectionPageID(Others));
            RenameInHeader(source, Rows, Rows, 9_999_999);
            Mark(source);
            source.Save(file.Filename, null);

            using var db = Rebuild(file.Filename);
            Ids(db, taken).Should().BeEquivalentTo(Enumerable.Range(1, DamagedLegacyFile.OtherCount).Select(x => (BsonValue)("other-" + x)));
            Ids(db, taken + "_").Should().BeEquivalentTo(Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(x => (BsonValue)x));
            Errors(db).Should().Contain(x => x.Contains($"its documents are in '{taken}_'"));
        }

        [Fact]
        public void Two_names_for_one_collection_do_not_duplicate_its_documents()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            var othersID = source.CollectionPageID(Others);
            RenameInHeader(source, Others, Others, source.CollectionPageID(Rows));
            Mark(source);
            source.Save(file.Filename, null);

            using var db = Rebuild(file.Filename);
            var kept = db.GetCollectionNames().Single(x => x == Rows || x == Others);
            Ids(db, kept).Should().HaveCount(DamagedLegacyFile.RowCount);
            Ids(db, "col_" + othersID).Should().HaveCount(DamagedLegacyFile.OtherCount);
            Errors(db).Should().Contain(x => x.Contains("have the same collection page"));
        }

        [Fact]
        public void A_size_limit_below_the_rebuilt_file_is_raised_and_reported()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            source.Header.Write(4L * PAGE_SIZE, EnginePragmas.P_LIMIT_SIZE);
            Mark(source);
            source.Save(file.Filename, null);

            using var db = Rebuild(file.Filename);
            Ids(db, Rows).Should().HaveCount(DamagedLegacyFile.RowCount);
            db.LimitSize.Should().BeGreaterThan(4 * PAGE_SIZE);
            Errors(db).Should().Contain(x => x.StartsWith("LIMIT_SIZE"));
        }

        [Fact]
        public void Damaged_settings_get_their_defaults_and_are_reported()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            source.Header.Write(-7, EnginePragmas.P_CHECKPOINT);
            source.Header.Write(0L, EnginePragmas.P_LIMIT_SIZE); // no limit in the first 5.x releases
            source.Header.Write(41, EnginePragmas.P_USER_VERSION);
            Mark(source);
            source.Save(file.Filename, null);

            using var db = Rebuild(file.Filename);
            db.CheckpointSize.Should().Be(1000);
            db.LimitSize.Should().Be(long.MaxValue);
            db.UserVersion.Should().Be(41);
            Errors(db).Should().ContainSingle().Which.Should().Contain("CHECKPOINT");
        }

        [Theory]
        [InlineData("no AutoRebuild")]
        [InlineData("read-only")]
        [InlineData("not allowed")]
        [InlineData("other collation")]
        [InlineData("write protected")]
        [InlineData("unknown collation")]
        public void A_damaged_header_is_not_rebuilt(string reason)
        {
            using var file = new TempFile();
            var source = new DamagedLegacyFile();
            if (reason == "unknown collation") source.Header.Write(0x00400000, EnginePragmas.P_COLLATION_SORT);
            else source.Header.Write(-1, HeaderPage.P_COLLECTIONS);
            source.Save(file.Filename, null);
            var bytes = File.ReadAllBytes(file.Filename);
            var settings = new EngineSettings
            {
                Filename = file.Filename,
                AutoRebuild = reason != "no AutoRebuild",
                ReadOnly = reason == "read-only",
                AutoRebuildAllowed = () => reason != "not allowed",
                Collation = reason == "other collation" ? Collation.Binary : null
            };

            var writeProtected = reason == "write protected";
            if (writeProtected) File.SetAttributes(file.Filename, FileAttributes.ReadOnly);
            try
            {
                // An administrator can write to it all the same
                if (writeProtected && CanWrite(file.Filename)) return;

                var error = Record.Exception(() => { using var engine = new LiteEngine(settings); });

                error.Should().NotBeNull();
                if (reason == "other collation") error.Message.Should().Contain("different from engine settings");
                else if (!writeProtected) Issue2953_Tests.AssertDamage(error);
            }
            finally
            {
                if (writeProtected) File.SetAttributes(file.Filename, FileAttributes.Normal);
            }

            File.ReadAllBytes(file.Filename).Should().Equal(bytes);
            File.Exists(Issue2953_Tests.BackupName(file.Filename)).Should().BeFalse();
        }

        [Fact]
        public void A_header_with_the_page_ID_of_an_encrypted_file_is_not_called_encrypted()
        {
            using var file = new TempFile();
            using var backup = new Issue2953_Tests.BackupFile(file.Filename);
            var source = new DamagedLegacyFile();
            source.Header.Write(1u, BasePage.P_PAGE_ID);
            source.Save(file.Filename, null);

            Issue2953_Tests.AssertDamage(Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose()));
            using (var db = Rebuild(file.Filename)) Ids(db, Rows).Should().HaveCount(DamagedLegacyFile.RowCount);

            source.Save(file.Filename, "secret");
            Record.Exception(() => Issue2953_Tests.Open(file.Filename, null, ConnectionType.Direct).Dispose())
                .Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_PASSWORD);
        }

        [Fact]
        public void Only_unreadable_bytes_let_a_rebuild_go_on()
        {
            foreach (var damage in new Exception[]
            {
                LiteException.InvalidDatafileState("damage"), new ArgumentOutOfRangeException(), new OverflowException(), new InvalidDataException(),
                new LiteException(LiteException.CORRUPT_DOCUMENT, new EndOfStreamException(), "the bytes of the document end")
            }) StorageDamage.IsDamage(damage).Should().BeTrue(damage.ToString());

            foreach (var failure in new Exception[]
            {
                new IOException(), new EndOfStreamException(), new UnauthorizedAccessException(), new OutOfMemoryException(), new ObjectDisposedException("stream")
            }) StorageDamage.IsDamage(failure).Should().BeFalse(failure.ToString());
        }

        /// <summary>Every byte of the two pages without which no collection is found, one at a time.</summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void No_single_byte_of_the_header_or_collection_page_costs_a_document(int part)
        {
            var healthy = new DamagedLegacyFile();
            var colID = healthy.CollectionPageID(Rows);
            // The signature and version identify the file, the collation and its stamp are stored nowhere else
            var header = Enumerable.Range(0, 260).Where(x => (x < HeaderPage.P_HEADER_INFO || x > HeaderPage.P_FILE_VERSION) &&
                (x < EnginePragmas.P_COLLATION_LCID || x >= EnginePragmas.P_TIMEOUT) &&
                (x < EnginePragmas.P_COLLATION_STAMP || x >= EnginePragmas.P_UTC_DATE));
            var positions = header.Concat(Enumerable.Range(0, 420).Select(x => (int)colID * PAGE_SIZE + x)).Where((x, i) => i % 4 == part);

            foreach (var position in positions)
            {
                foreach (var value in new byte[] { 0x00, 0xFF, (byte)(healthy.Bytes[position] ^ 0x01) })
                {
                    if (value == healthy.Bytes[position]) continue;

                    var source = new DamagedLegacyFile();
                    source.Bytes[position] = value;
                    using var file = new TempFile();
                    using var backup = new Issue2953_Tests.BackupFile(file.Filename);
                    source.Save(file.Filename, null);
                    var because = $"byte {position} is {value}";

                    // The first open can succeed, or find the damage only when it reads
                    var error = Record.Exception(() => ReadAll(file.Filename, false));
                    if (error != null) (error is LiteException).Should().BeTrue($"{because}: {error}");

                    List<BsonDocument> documents = null;
                    error = Record.Exception(() => documents = ReadAll(file.Filename, true));

                    // The damaged name or expression of a unique index can be a valid one that finds no key in any document
                    if (error is LiteException { ErrorCode: LiteException.INDEX_DUPLICATE_KEY } && !error.Message.Contains("'_id'")) continue;

                    error.Should().BeNull(because);
                    documents.Count(x => x["_id"].IsInt32).Should().Be(DamagedLegacyFile.RowCount, because);
                    documents.Count(x => x["_id"].IsString).Should().Be(DamagedLegacyFile.OtherCount, because);
                }
            }
        }

        private static List<BsonDocument> ReadAll(string filename, bool autoRebuild)
        {
            using var db = Issue2953_Tests.Open(filename, null, ConnectionType.Direct, autoRebuild);
            return db.GetCollectionNames().Where(x => x != "_rebuild_errors").ToArray().SelectMany(x => db.GetCollection(x).FindAll().ToArray()).ToList();
        }

        private static LiteDatabase Rebuild(string filename) => Issue2953_Tests.Open(filename, null, ConnectionType.Direct, autoRebuild: true);

        private static void Mark(DamagedLegacyFile source) => source.Header[HeaderPage.P_INVALID_DATAFILE_STATE] = 1;

        private static BsonValue[] Ids(LiteDatabase db, string collection) => db.GetCollection(collection).FindAll().Select(x => x["_id"]).ToArray();

        private static string[] Errors(LiteDatabase db) => db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray();

        private static void RenameInHeader(DamagedLegacyFile source, string name, string newName, uint pageID)
        {
            var header = new HeaderPage(source.Buffer(0));
            if (newName != name) header.RenameCollection(name, newName);
            header.DeleteCollection(newName);
            header.InsertCollection(newName, pageID);
            System.Buffer.BlockCopy(header.UpdateBuffer().Array, 0, source.Bytes, 0, PAGE_SIZE);
        }

        private static bool CanWrite(string filename)
        {
            try
            {
                using var stream = new FileStream(filename, FileMode.Open, FileAccess.Write);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
