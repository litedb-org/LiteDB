using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests.Engine;
using Xunit;

namespace LiteDB.Tests.Issues
{
    /// <summary>
    /// Damage in a file of the 5.x releases must be reported with the one error that starts AutoRebuild, and the
    /// rebuild must keep every document that can still be read and report the others.
    /// </summary>
    public class Issue2953_Tests
    {
        private const string Password = "secret";

        public static IEnumerable<object[]> Damages() => Issue2953_Damages.All.Keys.Select(x => new object[] { x });

        [Theory]
        [MemberData(nameof(Damages))]
        public void Damage_is_reported_and_AutoRebuild_keeps_every_readable_document(string damage) =>
            this.Verify(damage, null, ConnectionType.Direct);

        [Theory]
        [MemberData(nameof(Damages))]
        public void Damage_in_an_encrypted_file_is_reported_and_rebuilt(string damage) =>
            this.Verify(damage, Password, ConnectionType.Direct);

        // One of each kind: a Shared connection reads and rebuilds with the same engine
        public static IEnumerable<object[]> KindsOfDamage() => Issue2953_Damages.All.Keys.GroupBy(x => x.Split(':')[0]).Select(x => new object[] { x.First() });

        [Theory]
        [MemberData(nameof(KindsOfDamage))]
        public void Damage_in_a_shared_file_is_reported_and_rebuilt(string damage) =>
            this.Verify(damage, null, ConnectionType.Shared);

        private void Verify(string damage, string password, ConnectionType connection)
        {
            var source = new DamagedLegacyFile();
            var colID = source.CollectionPageID(DamagedLegacyFile.Rows);
            var othersID = source.CollectionPageID(DamagedLegacyFile.Others);
            var lost = Issue2953_Damages.All[damage](source);
            using var file = new TempFile();
            using var backup = new BackupFile(file.Filename);
            source.Save(file.Filename, password);
            var bytes = File.ReadAllBytes(file.Filename);

            // Reading never changes the file
            var error = Record.Exception(() => ReadEverything(file.Filename, password, connection, readOnly: true));
            if (Issue2953_Damages.HarmlessToRead.Contains(damage)) error.Should().BeNull();
            else AssertDamage(error);
            File.ReadAllBytes(file.Filename).Should().Equal(bytes);

            // A writable open is refused, twice with the same error, and leaves at most the mark
            for (var i = 0; i < 2; i++)
            {
                AssertDamage(Record.Exception(() => ReadEverything(file.Filename, password, connection)));
                AssertOnlyMarked(file.Filename, password, source.Bytes);
            }

            using (var db = Open(file.Filename, password, connection, autoRebuild: true))
            {
                var expected = Enumerable.Range(1, DamagedLegacyFile.RowCount).Select(DamagedLegacyFile.Row).ToList();
                // Without its entry in the file header a collection is kept under a name made from its page number
                var collection = damage.StartsWith("header: collection") ? "col_" + colID : DamagedLegacyFile.Rows;
                var others = damage.StartsWith("header: collection list") ? "col_" + othersID : DamagedLegacyFile.Others;
                var rows = db.GetCollection(collection).FindAll().ToDictionary(x => x["_id"].AsInt32);
                var missing = expected.Where(x => !rows.ContainsKey(x["_id"])).Select(x => x["_id"].AsInt32).ToArray();

                missing.Should().Equal(lost, "every other document can be read");
                foreach (var row in expected.Where(x => rows.ContainsKey(x["_id"])))
                {
                    rows[row["_id"]].ToString().Should().Be(row.ToString());
                }
                var reports = db.GetCollection("_rebuild_errors").FindAll().Select(x => x["message"].AsString).ToArray();
                foreach (var id in lost)
                {
                    reports.Should().Contain(x => x.StartsWith($"Document {id} at "), "a lost document must be reported");
                }

                db.GetCollection(others).FindAll().OrderBy(x => x["value"].AsInt32)
                    .Should().Equal(Enumerable.Range(1, DamagedLegacyFile.OtherCount).Select(DamagedLegacyFile.Other));
                db.GetCollection(DamagedLegacyFile.Rows).Insert(DamagedLegacyFile.Row(1000));
            }

            File.Exists(backup.Name).Should().BeTrue("the rebuild keeps the damaged file");
            using (var db = Open(file.Filename, password, connection))
            {
                db.GetCollection(DamagedLegacyFile.Rows).FindById(1000).ToString().Should().Be(DamagedLegacyFile.Row(1000).ToString());
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void A_file_that_lost_its_end_is_reported_and_keeps_the_rest(string password)
        {
            var source = new DamagedLegacyFile();
            var end = source.Pages(DamagedLegacyFile.Rows, PageType.Data).Last();
            var lost = source.RowsOnPage(end);
            source.Truncate(end);
            using var file = new TempFile();
            using var backup = new BackupFile(file.Filename);
            source.Save(file.Filename, password);

            AssertDamage(Record.Exception(() => ReadEverything(file.Filename, password, ConnectionType.Direct, readOnly: true)));
            AssertDamage(Record.Exception(() => ReadEverything(file.Filename, password, ConnectionType.Direct)));

            using var db = Open(file.Filename, password, ConnectionType.Direct, autoRebuild: true);
            db.GetCollection(DamagedLegacyFile.Rows).FindAll().Select(x => x["_id"].AsInt32)
                .Should().Contain(Enumerable.Range(1, DamagedLegacyFile.RowCount).Except(lost));
            db.GetCollection("_rebuild_errors").FindAll().Should().Contain(x => x["message"].AsString.StartsWith("LastPageID "));
        }

        [Theory]
        [InlineData(null)]
        [InlineData(Password)]
        public void Healthy_file_opens_without_a_rebuild(string password)
        {
            using var file = new TempFile();
            new DamagedLegacyFile().Save(file.Filename, password);

            ReadEverything(file.Filename, password, ConnectionType.Direct, readOnly: true);
            using (var db = Open(file.Filename, password, ConnectionType.Direct, autoRebuild: true))
            {
                ReadEverything(db);
                db.CollectionExists("_rebuild_errors").Should().BeFalse();
            }
            File.Exists(BackupName(file.Filename)).Should().BeFalse();
        }

        /// <summary>Deletes the copy that a rebuild leaves next to the file.</summary>
        internal sealed class BackupFile : IDisposable
        {
            internal string Name { get; }

            private readonly string _log;

            internal BackupFile(string filename)
            {
                this.Name = BackupName(filename);
                _log = FileHelper.GetLogFile(filename);
            }

            public void Dispose()
            {
                WindowsFileRelease.Retry(() => File.Delete(this.Name));
                WindowsFileRelease.Retry(() => File.Delete(FileHelper.GetSuffixFile(_log, "-backup", false)));
            }
        }

        internal static string BackupName(string filename) => FileHelper.GetSuffixFile(filename, "-backup", false);

        internal static LiteDatabase Open(string filename, string password, ConnectionType connection, bool autoRebuild = false, bool readOnly = false) =>
            new LiteDatabase(new ConnectionString
            {
                Filename = filename,
                Password = password,
                Connection = connection,
                AutoRebuild = autoRebuild,
                ReadOnly = readOnly,
                LegacyIndexScan = readOnly,
                // Only a file with a damaged collation needs it
                Collation = autoRebuild ? Collation.Default : null
            });

        private static void ReadEverything(string filename, string password, ConnectionType connection, bool readOnly = false)
        {
            using var db = Open(filename, password, connection, readOnly: readOnly);
            ReadEverything(db);
        }

        /// <summary>Read the documents, the keys of every index, and follow every document to its index nodes.</summary>
        private static void ReadEverything(LiteDatabase db)
        {
            var rows = db.GetCollection(DamagedLegacyFile.Rows);
            rows.FindAll().Count().Should().Be(DamagedLegacyFile.RowCount);
            db.GetCollection(DamagedLegacyFile.Others).FindAll().Count().Should().Be(DamagedLegacyFile.OtherCount);
            rows.Find("$.name >= 'name-'").Count().Should().Be(DamagedLegacyFile.RowCount);
            rows.Find("UPPER($.name) >= 'NAME-'").Count().Should().Be(DamagedLegacyFile.RowCount);
            rows.Find("$.group >= 0").Count().Should().Be(DamagedLegacyFile.RowCount);
        }

        [Fact]
        public void A_node_with_too_few_levels_is_damage_and_not_a_duplicate_key()
        {
            for (var id = 1; id <= DamagedLegacyFile.RowCount; id++)
            {
                var source = new DamagedLegacyFile();
                var node = source.NodeBytes("name", DamagedLegacyFile.Row(id)["name"]);
                if (node[1] < 2) continue;

                node[1]--;
                using var file = new TempFile();
                using var backup = new BackupFile(file.Filename);
                source.Save(file.Filename, null);

                AssertDamage(Record.Exception(() => Open(file.Filename, null, ConnectionType.Direct).Dispose()));
                using var db = Open(file.Filename, null, ConnectionType.Direct, autoRebuild: true);
                db.GetCollection(DamagedLegacyFile.Rows).Count().Should().Be(DamagedLegacyFile.RowCount);
            }
        }

        internal static void AssertDamage(Exception error) =>
            error.Should().BeOfType<LiteException>().Which.ErrorCode.Should().Be(LiteException.INVALID_DATAFILE_STATE, error.ToString());

        private static void AssertOnlyMarked(string filename, string password, byte[] source)
        {
            var pages = DamagedLegacyFile.ReadPages(filename, password);
            pages[HeaderPage.P_INVALID_DATAFILE_STATE] = 0;
            pages.Should().Equal(source, "a refused open must not change the file");
        }
    }
}
