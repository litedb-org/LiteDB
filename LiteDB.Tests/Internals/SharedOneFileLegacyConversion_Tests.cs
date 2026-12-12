#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Tests.Regressions;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// The default (one-file) writable Shared open of a database a crashed LiteDB 5.x application
    /// left behind: data plus a non-empty legacy log. The open converts it exactly as Direct does,
    /// as the only participant, and refuses exactly the pairs Direct refuses, leaving both files.
    /// </summary>
    [Trait("Category", "IoSafety")]
    public class SharedOneFileLegacyConversion_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-5x-convert-" + Guid.NewGuid().ToString("N"));

        private readonly ITestOutputHelper _output;

        public SharedOneFileLegacyConversion_Tests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_directory);
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        public enum Opener { Engine, ConnectionString }

        [OneFileTheory]
        [InlineData(null, Opener.Engine, false)]
        [InlineData("wal-secret", Opener.Engine, false)]
        [InlineData(null, Opener.ConnectionString, false)]
        [InlineData("wal-secret", Opener.ConnectionString, false)]
        [InlineData(null, Opener.Engine, true)]
        [InlineData("wal-secret", Opener.Engine, true)]
        public void Genuine_5_0_21_pair_with_a_leftover_log_is_converted_by_the_default_writable_Shared_open(string password, Opener opener, bool coordination)
        {
            var (data, wal) = Genuine(password);
            var direct = this.Convert("direct", data, wal, password, Direct);
            direct.Values.Should().Equal(new[] { 7, 8 }, "Direct is the reference conversion of the same pair");

            var filename = this.Place("shared", data, wal);
            if (coordination) SeedLegacyCoordination(filename);
            var shared = this.Open(filename, password, opener);
            shared.Error.Should().BeNull("the only participant converts the pair as Direct does");
            shared.OneFile.Should().NotBe(false, "a database without live legacy participants is a one-file participant");
            shared.Values.Should().Equal(7, 8);
            shared.Dump.Should().Equal(direct.Dump, "the conversion must produce what Direct produces from the same pair");
            if (coordination) SharedOfflineUpgrade.HasLegacyRemnants(filename).Should().BeFalse();

            var log = FileHelper.GetLogFile(filename);
            LegacyLogGone(log, wal, password);
            _output.WriteLine($"log after conversion: Shared {LogState(log, password)}, Direct {LogState(FileHelper.GetLogFile(direct.Filename), password)}");
            LogState(log, password).Should().Be(LogState(FileHelper.GetLogFile(direct.Filename), password), "both conversions end in the same log state");
            if (password == null)
                File.ReadAllBytes(filename)[HeaderPage.P_FILE_VERSION].Should().BeGreaterThanOrEqualTo(HeaderPage.CHECKSUM_FILE_VERSION);

            // The converted database is ordinary for every opener, twice each.
            foreach (var mode in new[] { "default", "readonly", "lease", "direct" })
                for (var open = 0; open < 2; open++)
                    Reopen(filename, password, mode).Should().Equal(direct.Dump, "{0} open #{1}", mode, open);
        }

        // The open-time validation of #3137 runs before the conversion: whatever Direct refuses,
        // the default writable Shared open refuses too, and both files stay byte-identical.
        [OneFileTheory]
        [InlineData("foreign-log", null)]
        [InlineData("modern-wal", null)]
        [InlineData("modern-wal", "migration-power-loss")]
        [InlineData("torn-tail", null)]
        [InlineData("torn-tail", "wal-secret")]
        [InlineData("page-type", null)]
        public void Leftover_log_beside_5_x_data_gets_the_Direct_outcome_on_the_default_writable_Shared_open(string variant, string password)
        {
            var (data, wal) = Variant(variant, password);
            var direct = this.Convert("direct", data, wal, password, Direct);

            var filename = this.Place("shared", data, wal);
            var log = FileHelper.GetLogFile(filename);
            _output.WriteLine($"{variant}: Direct {(direct.Error == null ? "accepted " + string.Join(",", direct.Values) : "refused " + direct.Error.Message)}");
            for (var open = 0; open < 2; open++)
            {
                var shared = this.Open(filename, password, Opener.Engine);
                _output.WriteLine($"  Shared #{open}: {(shared.Error == null ? "accepted " + string.Join(",", shared.Values) : "refused " + shared.Error.Message)}");
                if (direct.Error != null)
                {
                    shared.Error.Should().NotBeNull("Direct refuses this pair ({0})", direct.Error.Message);
                    shared.Error.Should().BeOfType(direct.Error.GetType());
                    (shared.Error as LiteException)?.ErrorCode.Should().Be(((LiteException)direct.Error).ErrorCode, shared.Error.Message);
                    File.ReadAllBytes(filename).Should().Equal(data, "a refused conversion changes neither file");
                    File.ReadAllBytes(log).Should().Equal(wal);
                }
                else
                {
                    shared.Error.Should().BeNull("Direct accepts this pair");
                    shared.Dump.Should().Equal(direct.Dump);
                    LegacyLogGone(log, wal, password);
                }
            }
        }

        internal static (byte[] Data, byte[] Wal) Genuine(string password) => (
            ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain.db" : "encrypted.db"),
            ConvertedWalFiles.Entry("LegacyWal_5_0_21.zip", password == null ? "plain-log.db" : "encrypted-log.db"));

        private static (byte[] Data, byte[] Wal) Variant(string variant, string password)
        {
            if (variant == "modern-wal")
            {
                // A checksummed (v6) WAL beside the legacy data it does not belong to.
                using var files = new ConvertedWalFiles(password);
                return (files.Legacy, files.Wal);
            }
            var (data, wal) = Genuine(password);
            switch (variant)
            {
                case "foreign-log":
                    // A legacy log of another 5.0.21 database beside these data.
                    return (ConvertedWalFiles.Entry("IndexMigration_5_0_21.zip", "plain.db"), wal);
                case "torn-tail":
                    // A crash inside the last legacy page write.
                    return (data, wal.Take(wal.Length - 100).ToArray());
                case "page-type":
                    var damaged = (byte[])wal.Clone();
                    damaged[damaged.Length - Constants.PAGE_SIZE + BasePage.P_PAGE_TYPE] = 0xEE;
                    return (data, damaged);
                default: throw new ArgumentOutOfRangeException(nameof(variant));
            }
        }

        internal sealed class Result
        {
            public Exception Error;
            public bool? OneFile;
            public int[] Values;
            public string[] Dump;
            public string Filename;
        }

        private static Result Direct(string filename, string password)
        {
            using var db = new LiteDatabase(new ConnectionString { Filename = filename, Password = password });
            return Read(db, null);
        }

        private Result Convert(string name, byte[] data, byte[] wal, string password, Func<string, string, Result> open)
        {
            var filename = this.Place(name, data, wal);
            Result result;
            try { result = open(filename, password); }
            catch (Exception ex) { result = new Result { Error = ex }; }
            result.Filename = filename;
            return result;
        }

        private Result Open(string filename, string password, Opener opener)
        {
            try
            {
                if (opener == Opener.ConnectionString)
                {
                    using var db = new LiteDatabase(new ConnectionString { Filename = filename, Password = password, Connection = ConnectionType.Shared });
                    return Read(db, null);
                }
                // No SharedOneFile choice: the selection an application gets by default.
                SharedMemoryReaderTable table;
                Result result;
                using (var engine = new SharedEngine(new EngineSettings { Filename = filename, Password = password }))
                using (var db = new LiteDatabase(engine, disposeOnClose: false))
                {
                    table = engine.MappedReaderTable;
                    result = Read(db, table != null);
                }
                if (table != null) SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
                return result;
            }
            catch (Exception ex) when (!(ex is Xunit.Sdk.XunitException)) { return new Result { Error = ex }; }
        }

        internal static string[] Reopen(string filename, string password, string mode)
        {
            if (mode == "direct")
            {
                using var direct = new LiteDatabase(new ConnectionString { Filename = filename, Password = password });
                return Read(direct, null).Dump;
            }
            var settings = new EngineSettings { Filename = filename, Password = password };
            if (mode == "readonly") { settings.ReadOnly = true; settings.LegacyIndexScan = true; }
            if (mode == "lease") settings.SharedOneFile = false;
            SharedMemoryReaderTable table;
            string[] dump;
            using (var engine = new SharedEngine(settings))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                table = engine.MappedReaderTable;
                if (mode != "lease") table.Should().NotBeNull("{0} selects the one-file participant", mode);
                dump = Read(db, table != null).Dump;
            }
            if (table != null) SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(5)).Should().BeTrue();
            return dump;
        }

        internal static Result Read(LiteDatabase db, bool? oneFile)
        {
            var values = db.GetCollection("rows").FindAll().OrderBy(x => x["_id"].AsInt32).Select(x => x["value"].AsInt32).ToArray();
            var dump = db.GetCollectionNames().OrderBy(x => x, StringComparer.Ordinal)
                .SelectMany(name => db.GetCollection(name).FindAll().Select(doc => name + ":" + JsonSerializer.Serialize(doc)).OrderBy(x => x, StringComparer.Ordinal))
                .Concat(db.GetCollection("$indexes").FindAll()
                    .Select(x => "$indexes:" + x["collection"].AsString + "/" + x["name"].AsString + "/" + x["expression"].AsString + "/" + x["unique"].AsBoolean)
                    .OrderBy(x => x, StringComparer.Ordinal))
                .Concat(new[] { "user_version:" + db.UserVersion, "collation:" + db.Collation })
                .ToArray();
            return new Result { OneFile = oneFile, Values = values, Dump = dump };
        }

        internal static void LegacyLogGone(string log, byte[] wal, string password = null)
        {
            var state = LogState(log, password);
            state.Should().NotBe("legacy", "the legacy log must have been drained and replaced");
            if (File.Exists(log)) File.ReadAllBytes(log).Should().NotEqual(wal);
        }

        /// <summary>absent, empty, wal (a checksummed frame first) or legacy.</summary>
        internal static string LogState(string log, string password)
        {
            if (!File.Exists(log)) return "absent";
            var bytes = File.ReadAllBytes(log);
            if (bytes.Length == 0) return "empty";
            var plain = ConvertedWalFiles.Plaintext(bytes, password);
            return plain.Length >= WalChecksum.FrameSize && WalChecksum.IsFrame(plain.Take(WalChecksum.FrameSize).ToArray(), 0) ? "wal" : "legacy";
        }

        private string Place(string name, byte[] data, byte[] wal)
        {
            var directory = Path.Combine(_directory, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(directory);
            var filename = Path.Combine(directory, "test.db");
            File.WriteAllBytes(filename, data);
            File.WriteAllBytes(FileHelper.GetLogFile(filename), wal);
            return filename;
        }

        // What a stopped legacy Shared family leaves behind.
        internal static void SeedLegacyCoordination(string filename)
        {
            Directory.CreateDirectory(filename + "-readers");
            var name = Path.Combine(filename + "-readers", "slots-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(name + ".lease", Array.Empty<byte>());
            File.WriteAllBytes(name + ".slots", new byte[8]);
            var header = new SharedCoordinationProtocol.Header(SharedCoordinationProtocol.CreateParticipation(filename), false);
            File.WriteAllBytes(filename + "-shared-live", header.Bytes);
            File.WriteAllBytes(filename + "-shared-state", SharedCoordinationProtocol.CreatePage(header));
            File.WriteAllBytes(filename + "-shared-disabled", BitConverter.GetBytes(SharedCoordinationProtocol.Magic));
            File.WriteAllBytes(filename + "-shm", SharedCoordinationProtocol.CreatePage(header));
        }
    }
}
#endif
