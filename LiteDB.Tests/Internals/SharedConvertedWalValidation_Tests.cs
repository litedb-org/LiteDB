#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Tests.Regressions;
using Xunit;

namespace LiteDB.Internals
{
    // The open-time rules of #3137 (a modern WAL beside legacy data) reached through Shared
    // openers: the lease-file path opens an engine per operation, the one-file path already
    // opens and recovers while a process attaches.
    [Trait("Category", "IoSafety")]
    public class SharedConvertedWalValidation_Tests
    {
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("migration-power-loss", false)]
        [InlineData("migration-power-loss", true)]
        public void Converted_wal_beside_legacy_data_is_refused_by_leased_Shared_without_mutation(string password, bool readOnly) =>
            Refused(false, password, readOnly);

        [OneFileTheory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("migration-power-loss", false)]
        [InlineData("migration-power-loss", true)]
        public void Converted_wal_beside_legacy_data_is_refused_by_one_file_Shared_without_mutation(string password, bool readOnly) =>
            Refused(true, password, readOnly);

        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("migration-power-loss", false)]
        [InlineData("migration-power-loss", true)]
        public void Short_wal_deleted_before_inspection_opens_as_a_missing_wal_in_leased_Shared(string password, bool readOnly) =>
            ShortWalRemoved(false, password, readOnly);

        [OneFileTheory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("migration-power-loss", false)]
        [InlineData("migration-power-loss", true)]
        public void Short_wal_deleted_before_inspection_opens_as_a_missing_wal_in_one_file_Shared(string password, bool readOnly) =>
            ShortWalRemoved(true, password, readOnly);

        private static void Refused(bool oneFile, string password, bool readOnly)
        {
            using var source = new ConvertedWalFiles(password);
            using var files = new Files(source, oneFile, password, readOnly);
            var expected = files.ExpectedRows();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                files.Install(source.Legacy, source.Wal);
                // Refused twice: a refusal must not leave a participant, a cached handle or a
                // repaired byte behind that lets the next opener in.
                for (var open = 0; open < 2; open++)
                {
                    Action read = () => files.ReadRows(null);
                    read.Should().Throw<LiteException>().Where(x => x.ErrorCode == LiteException.INVALID_DATABASE)
                        .WithMessage("*log*data file*");
                    File.ReadAllBytes(files.Filename).Should().Equal(source.Legacy);
                    File.ReadAllBytes(files.LogName).Should().Equal(source.Wal, "recovery evidence must survive refusal and cleanup");
                }
                // The documented way out: the same Shared opener accepts the data file alone.
                File.Delete(files.LogName);
                files.ReadRows(null).Should().Equal(expected);
            }
        }

        private static void ShortWalRemoved(bool oneFile, string password, bool readOnly)
        {
            using var source = new ConvertedWalFiles(password);
            using var files = new Files(source, oneFile, password, readOnly);
            var expected = files.ExpectedRows();
            var tail = password == null
                ? new byte[96]
                : ConvertedWalFiles.Rewrite(source.Wal, password, bytes => Array.Clear(bytes, 0, bytes.Length))
                    .Take(Constants.PAGE_SIZE + 96).ToArray();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                files.Install(source.Legacy, tail);
                var removed = 0;
                files.ReadRows(() => { removed++; File.Delete(files.LogName); }).Should().Equal(expected);
                removed.Should().Be(1, "the short log reaches format inspection exactly once");
                if (readOnly) File.ReadAllBytes(files.Filename).Should().Equal(source.Legacy);
            }
        }

        private sealed class Files : IDisposable
        {
            private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-3137-shared-" + Guid.NewGuid().ToString("N"));
            private readonly ConvertedWalFiles _source;
            private readonly bool _oneFile;
            private readonly string _password;
            private readonly bool _readOnly;
            internal string Filename => Path.Combine(_directory, "test.db");
            internal string LogName => FileHelper.GetLogFile(Filename);

            internal Files(ConvertedWalFiles source, bool oneFile, string password, bool readOnly)
            {
                _source = source;
                _oneFile = oneFile;
                _password = password;
                _readOnly = readOnly;
                Directory.CreateDirectory(_directory);
            }

            internal void Install(byte[] data, byte[] wal)
            {
                File.WriteAllBytes(Filename, data);
                File.WriteAllBytes(LogName, wal);
            }

            // What a plain engine reads from the legacy data file alone.
            internal string[] ExpectedRows()
            {
                File.WriteAllBytes(_source.Filename, _source.Legacy);
                File.Delete(_source.LogName);
                using var db = _source.Open(readOnly: true);
                var rows = db.GetCollection("rows").FindAll().OrderBy(x => x["_id"]).Select(x => x.ToString()).ToArray();
                rows.Should().NotBeEmpty();
                return rows;
            }

            internal string[] ReadRows(Action beforeLogValidationOpen)
            {
                var settings = new EngineSettings
                {
                    Filename = Filename, Password = _password, ReadOnly = _readOnly, LegacyIndexScan = _readOnly,
                    SharedOneFile = _oneFile, BeforeLogValidationOpen = beforeLogValidationOpen
                };
                using var engine = new SharedEngine(settings);
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                return db.GetCollection("rows").FindAll().OrderBy(x => x["_id"]).Select(x => x.ToString()).ToArray();
            }

            public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);
        }
    }
}
#endif
