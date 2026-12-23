#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Tests;
using LiteDB.Tests.Engine;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// Modelled power loss in the conversion that the default (one-file) writable Shared open runs on a
    /// LiteDB 5.0.21 pair with a leftover log. The one-file bootstrap itself needs real files (mapped
    /// authority, native admission) and its WAL writer writes through the file handle, so the modelled
    /// device (<see cref="IndexMigrationCrashDevice"/>: only synced bytes survive, a write may tear after
    /// 15 bytes, a truncation may persist before its sync) cannot sit under it. This drives the same
    /// <c>LiteEngine</c> conversion on the device under the bootstrap core's exact coordination: a mapped
    /// write-admission signal whose truncate lease proves sole access, and a reader registry that is not
    /// published yet (null). Every durable image at every write, sync and truncate boundary of the
    /// conversion and its close is then opened through each opener mode on real files: default writable
    /// (one-file), read-only (one-file, which must change neither file), lease-file Shared and Direct.
    /// Each must return what Direct converts from the untouched pair.
    /// </summary>
    [Trait("Category", "IoSafety")]
    public class SharedOneFileConversionPowerLoss_Tests : IDisposable
    {
        private readonly ITestOutputHelper _output;
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-5x-convert-power-" + Guid.NewGuid().ToString("N"));

        public SharedOneFileConversionPowerLoss_Tests(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_directory);
        }

        public void Dispose() => WindowsFileRelease.DeleteDirectory(_directory);

        [OneFileTheory]
        [InlineData(null)]
        [InlineData("wal-secret")]
        public void Every_power_loss_image_of_the_default_Shared_conversion_opens_in_every_mode(string password)
        {
            var (data, wal) = SharedOneFileLegacyConversion_Tests.Genuine(password);
            var reference = this.Place("reference", data, wal);
            var expected = SharedOneFileLegacyConversion_Tests.Reopen(reference, password, "direct");
            expected.Should().Contain("rows:{\"_id\":2,\"value\":8}", "the reference keeps the log-only commit");

            using var device = new IndexMigrationCrashDevice(data, wal);
            using (new LiteEngine(BootstrapSettings(device, password))) { device.Stage = "close"; }
            device.Armed = false;
            device.Events.Should().Contain("migration:data.torn-write", "the drain must have written data pages");
            device.Events.Should().Contain(e => e.StartsWith("migration:log.", StringComparison.Ordinal) && e.EndsWith("truncate", StringComparison.Ordinal),
                "the conversion must have replaced the legacy log");
            var images = device.Images.GroupBy(Signature).Select(x => x.First()).ToArray();
            _output.WriteLine($"boundaries={device.PhysicalBoundaries} distinct images={images.Length} events={string.Join(",", device.Events.OrderBy(x => x))}");

            // The completed run is a converted database too.
            var completed = new IndexMigrationCrashDevice.Image { Data = device.Data.ToArray(), Log = device.Log.ToArray(), Event = "completed" };
            foreach (var image in images.Append(completed))
            foreach (var mode in new[] { "default", "readonly", "lease", "direct" })
            {
                var filename = this.Place(mode, image.Data, image.Log);
                var log = FileHelper.GetLogFile(filename);
                try
                {
                    SharedOneFileLegacyConversion_Tests.Reopen(filename, password, mode).Should().Equal(expected);
                    if (mode == "readonly")
                    {
                        File.ReadAllBytes(filename).Should().Equal(image.Data, "a read-only participant must not run destructive recovery");
                        (File.Exists(log) ? File.ReadAllBytes(log) : Array.Empty<byte>()).Should().Equal(image.Log);
                    }
                    // Whatever the first opener did, every later opener meets a complete database.
                    SharedOneFileLegacyConversion_Tests.Reopen(filename, password, "default").Should().Equal(expected);
                    SharedOneFileLegacyConversion_Tests.Reopen(filename, password, "direct").Should().Equal(expected);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Power loss at {image.Event} ({image.Data.Length}/{image.Log.Length} bytes), first opener {mode}", ex);
                }
                finally { WindowsFileRelease.DeleteDirectory(Path.GetDirectoryName(filename)); }
            }
        }

        /// <summary>The settings the one-file bootstrap core converts with, on the modelled device.</summary>
        private static EngineSettings BootstrapSettings(IndexMigrationCrashDevice device, string password) => new EngineSettings
        {
            DataStream = device.Data,
            LogStream = device.Log,
            Password = password,
            DurableCommits = true,
            TransactionPageLimit = 4,
            CoordinationSignals = new SoleConversionSignals(),
            // The bootstrap's reader table is not published yet: its registry cannot be inspected.
            SharedReaderVersions = () => null
        };

        /// <summary>A mapped participant that holds sole access (bootstrap mutex and exclusive DMS).</summary>
        private sealed class SoleConversionSignals : IWriteAdmissionSignals
        {
            public void ValidateWrite() { }
            public void FenceUncertain() { }
            public void Stopped(long tenure) { }
            public void BindState(EngineState state, long tenure) { }
            public IDisposable TryEnterTruncate() => new Lease();
            public int[] LocalReaders() => new int[0];
            // The product default, as the bootstrap core's reader table reports it.
            public bool TruncateWithPeers => true;
            public IDisposable TryEnterReset() => new Lease();
            // The same unpublished registry as SharedReaderVersions: it cannot be inspected yet.
            public int[] FencedReaders() => null;
            public void WalHeld(long walBytes, long checkpointBytes, int oldestVersion) { }
            public void StructuralBegin() { }
            public void StructuralEnd(int version) { }
            public void SlotReused() { }
            public void Committed(int version) { }
            private sealed class Lease : IDisposable { public void Dispose() { } }
        }

        private static string Signature(IndexMigrationCrashDevice.Image image)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(image.Data)) + ":" + Convert.ToBase64String(sha.ComputeHash(image.Log));
        }

        private string Place(string name, byte[] data, byte[] wal)
        {
            var directory = Path.Combine(_directory, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(directory);
            var filename = Path.Combine(directory, "test.db");
            File.WriteAllBytes(filename, data);
            if (wal.Length != 0) File.WriteAllBytes(FileHelper.GetLogFile(filename), wal);
            return filename;
        }
    }
}
#endif
