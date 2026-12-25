#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// Process death in the middle of the default (one-file) writable Shared conversion of a
    /// LiteDB 5.x data and log pair: no disposal runs and the OS releases the mutexes, DMS and
    /// admission. Whichever mode opens next must recover the complete 5.x content (both committed
    /// rows), and the result must equal what Direct produces from the untouched pair.
    /// </summary>
    [Trait("Category", "IoSafety")]
    public class SharedOneFileLegacyConversionProcess_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-5x-convert-kill-" + Guid.NewGuid().ToString("N"));
        private bool _passed;

        public SharedOneFileLegacyConversionProcess_Tests() => Directory.CreateDirectory(_directory);

        public static TheoryData<string, string, string> Cuts()
        {
            var data = new TheoryData<string, string, string>();
            // The drain's data-file writes, the drained but not yet converted pair, and the
            // migration commit into the new checksummed WAL.
            foreach (var stage in new[] { "checkpoint-before-page-write", "checkpoint-after-data-flush", "wal-before-durable-flush", "wal-after-durable-flush" })
            foreach (var next in new[] { "default", "readonly", "lease", "direct" })
                data.Add(stage, next, null);
            foreach (var stage in new[] { "checkpoint-after-data-flush", "wal-before-durable-flush" })
                data.Add(stage, "default", "wal-secret");
            return data;
        }

        [OneFileTheory]
        [MemberData(nameof(Cuts))]
        public async Task Killed_conversion_is_recovered_by_the_next_opener_of_any_mode(string stage, string next, string password)
        {
            var (data, wal) = SharedOneFileLegacyConversion_Tests.Genuine(password);
            var reference = Path.Combine(_directory, "reference.db");
            File.WriteAllBytes(reference, data);
            File.WriteAllBytes(FileHelper.GetLogFile(reference), wal);
            var expected = SharedOneFileLegacyConversion_Tests.Reopen(reference, password, "direct");

            var filename = Path.Combine(_directory, "test.db");
            var log = FileHelper.GetLogFile(filename);
            File.WriteAllBytes(filename, data);
            File.WriteAllBytes(log, wal);
            using (var child = new MvccProcess("legacy-conversion-cut", filename, password, stage))
            {
                await child.Expect("ready");
                await child.Kill();
            }
            SharedOfflineUpgrade.HasLegacyRemnants(filename).Should().BeFalse("the killed opener was a one-file participant");
            File.Exists(filename + "-shm").Should().BeTrue();

            var crashedData = File.ReadAllBytes(filename);
            var crashedLog = File.Exists(log) ? File.ReadAllBytes(log) : null;
            SharedOneFileLegacyConversion_Tests.Reopen(filename, password, next).Should().Equal(expected,
                "the first {0} open after a death at {1} must recover every committed 5.x row", next, stage);
            if (next == "readonly")
            {
                File.ReadAllBytes(filename).Should().Equal(crashedData, "a read-only participant must not run destructive recovery");
                (File.Exists(log) ? File.ReadAllBytes(log) : null).Should().Equal(crashedLog);
            }
            // Every opener, twice, then meets a complete conversion.
            foreach (var mode in new[] { "default", "readonly", "lease", "direct" })
                for (var open = 0; open < 2; open++)
                    SharedOneFileLegacyConversion_Tests.Reopen(filename, password, mode).Should().Equal(expected, "{0} open #{1}", mode, open);
            SharedOneFileLegacyConversion_Tests.LogState(log, password).Should().NotBe("legacy");
            _passed = true;
        }

        // Sole access is the precondition of the conversion: while another process is attached
        // (here a read-only participant streaming the replayed log) the writable default open
        // refuses without touching either file, and converts once that participant is gone.
        [OneFileTheory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public async Task Attached_participant_blocks_the_conversion_until_it_is_gone(string password)
        {
            var (data, wal) = SharedOneFileLegacyConversion_Tests.Genuine(password);
            var filename = Path.Combine(_directory, "test.db");
            var log = FileHelper.GetLogFile(filename);
            File.WriteAllBytes(filename, data);
            File.WriteAllBytes(log, wal);
            using (var holder = new MvccProcess("legacy-readonly-hold", filename, password))
            {
                await holder.Expect("ready");
                for (var open = 0; open < 2; open++)
                {
                    Action convert = () => SharedOneFileLegacyConversion_Tests.Reopen(filename, password, "default");
                    var refused = convert.Should().Throw<LiteException>().Which;
                    refused.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
                    refused.Message.Should().Contain("a read-only connection counts").And.Contain("Close the other connections in every process");
                    File.ReadAllBytes(filename).Should().Equal(data, "a refused conversion changes neither file");
                    File.ReadAllBytes(log).Should().Equal(wal);
                }
                await holder.Kill();
            }
            SharedOneFileLegacyConversion_Tests.Reopen(filename, password, "default").Should()
                .Contain(new[] { "rows:{\"_id\":1,\"value\":7}", "rows:{\"_id\":2,\"value\":8}" });
            SharedOneFileLegacyConversion_Tests.LogState(log, password).Should().NotBe("legacy");
            _passed = true;
        }

        // The conversion's own precondition, independent of the drain: with an EMPTY legacy log the
        // drain has nothing to protect and succeeds, so only the up-front refusal keeps a writable
        // default open from converting (clearing the log, rewriting the header) while another
        // process is attached. It refuses with LOCK_TIMEOUT and changes neither file.
        [OneFileTheory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public async Task Attached_participant_blocks_the_conversion_of_a_pair_with_an_empty_log(string password)
        {
            var (data, _) = SharedOneFileLegacyConversion_Tests.Genuine(password);
            var filename = Path.Combine(_directory, "test.db");
            var log = FileHelper.GetLogFile(filename);
            File.WriteAllBytes(filename, data);
            File.WriteAllBytes(log, Array.Empty<byte>());
            using (var holder = new MvccProcess("legacy-readonly-hold", filename, password))
            {
                await holder.Expect("ready");
                for (var open = 0; open < 2; open++)
                {
                    Action convert = () => SharedOneFileLegacyConversion_Tests.Reopen(filename, password, "default");
                    var refused = convert.Should().Throw<LiteException>().Which;
                    refused.ErrorCode.Should().Be(LiteException.LOCK_TIMEOUT);
                    refused.Message.Should().Contain("a read-only connection counts").And.Contain("Close the other connections in every process");
                    File.ReadAllBytes(filename).Should().Equal(data, "a refused conversion changes neither file");
                    // An empty legacy log and a missing one are the same state; nothing was written to it.
                    (File.Exists(log) ? new FileInfo(log).Length : 0).Should().Be(0);
                }
                await holder.Kill();
            }
            SharedOneFileLegacyConversion_Tests.Reopen(filename, password, "default").Should()
                .Contain("rows:{\"_id\":1,\"value\":7}").And.NotContain("rows:{\"_id\":2,\"value\":8}");
            if (password == null)
                File.ReadAllBytes(filename)[HeaderPage.P_FILE_VERSION].Should().BeGreaterThanOrEqualTo(HeaderPage.CHECKSUM_FILE_VERSION);
            _passed = true;
        }

        public void Dispose()
        {
            if (_passed) WindowsFileRelease.DeleteDirectory(_directory);
            else Console.Error.WriteLine("Preserved failed conversion-kill database: " + _directory);
        }
    }
}
#endif
