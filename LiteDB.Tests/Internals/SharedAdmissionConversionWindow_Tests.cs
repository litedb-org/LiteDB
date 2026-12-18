#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A Shared holder converts its own shared native admission to exclusive for the legacy-to-mapped
    /// coordination upgrade (ExclusiveOffline), for a rebuild's replacement (LockReplacement) and for the
    /// linger handoff's maintenance probe (TryProbeExclusive). Windows
    /// cannot convert a range lock in place, and a Direct opener does not take the path mutex, so no
    /// admission may start at the conversion point: the opener must be refused and the holder must end
    /// with shared or exclusive admission, never with none (ext-win-conversion, r-ls4-O1).
    /// </summary>
    [Trait("Category", "IoSafety")]
    public class SharedAdmissionConversionWindow_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "conversion-window-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedAdmissionConversionWindow_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(Filename);
            db.GetCollection("docs").Insert(Enumerable.Range(1, 32).Select(id => new BsonDocument { ["_id"] = id, ["value"] = id * 3 }));
        }

        // A real Direct opener in another process, started at the conversion point of a real
        // one-file writable Shared open that upgrades legacy coordination files.
        [OneFileTheory]
        [InlineData("direct-host-refused")]
        [InlineData("direct-host-readonly-refused")]
        public void Direct_process_at_the_conversion_point_is_refused_and_the_upgrade_completes(string mode)
        {
            SharedOfflineUpgrade_Tests.Seed(Filename);
            var data = File.ReadAllBytes(Filename);
            var hits = 0;
            NativeAdmission.ConversionWindow = path =>
            {
                if (hits++ != 0) return;
                path.Should().Be(DatabaseFileIdentity.CanonicalPath(Filename));
                // The child throws unless its Direct open is refused with an admission error.
                MvccProcess.Run(mode, Filename, null).GetAwaiter().GetResult();
            };
            try
            {
                using var engine = new SharedEngine(new EngineSettings { Filename = Filename, SharedOneFile = true });
                NativeAdmission.ConversionWindow = null;
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection("docs").Count().Should().Be(32);
            }
            finally { NativeAdmission.ConversionWindow = null; }
            hits.Should().Be(1, "the writable one-file open converts the legacy coordination exactly once");
            SharedOfflineUpgrade.HasLegacyRemnants(Filename).Should().BeFalse();
            File.ReadAllBytes(Filename).Length.Should().BeGreaterOrEqualTo(data.Length);
            using (var direct = new LiteDatabase(Filename))
                direct.GetCollection("docs").FindAll().Select(d => d["value"].AsInt32).Should().Equal(Enumerable.Range(1, 32).Select(id => id * 3));
        }

        // The same, at the native level, for both conversions; a shared peer that already holds
        // admission makes the conversion fail, and the converter must keep its shared admission.
        [Theory]
        [InlineData("offline", false)] [InlineData("offline", true)]
        [InlineData("replacement", false)] [InlineData("replacement", true)]
        [InlineData("probe", false)] [InlineData("probe", true)]
        public void Admission_at_the_conversion_point_is_refused_and_shared_admission_survives(string conversion, bool peer)
        {
            var settings = new EngineSettings { Filename = Filename, SharedOneFile = true };
            var candidate = Filename + ".candidate";
            File.Copy(Filename, candidate);
            using var admission = NativeAdmission.Open(settings, true);
            var peerLock = peer ? new DatabaseFileLock(settings.Filename, false, false) : null;
            peerLock?.Admit(true);
            bool? directRefused = null, readOnlyRefused = null;
            NativeAdmission.ConversionWindow = _ =>
            {
                directRefused ??= DirectRefused(settings.Filename, readOnly: false);
                readOnlyRefused ??= DirectRefused(settings.Filename, readOnly: true);
            };
            try
            {
                Action convert = conversion == "offline"
                    ? () =>
                    {
                        using var path = NativeAdmission.EnterPath(settings.Filename);
                        using var exclusive = admission.ExclusiveOffline();
                        DirectRefused(settings.Filename, readOnly: false).Should().BeTrue("exclusive admission is held");
                    }
                    : () =>
                    {
                        using var replacement = NativeAdmission.LockReplacement(settings, candidate);
                        DirectRefused(settings.Filename, readOnly: false).Should().BeTrue("exclusive admission is held");
                    };
                if (conversion == "probe")
                {
                    using var path = NativeAdmission.EnterPath(settings.Filename);
                    admission.TryProbeExclusive().Should().Be(!peer, "only another process's admission makes the probe fail");
                }
                else if (peer) convert.Should().Throw<IOException>("another process still holds shared admission");
                else convert();
            }
            finally
            {
                NativeAdmission.ConversionWindow = null;
                peerLock?.Dispose();
            }
            directRefused.Should().BeTrue("a Direct admission must never start inside the conversion");
            readOnlyRefused.Should().BeTrue("a read-only Direct admission must never start inside the conversion");
            admission.EnsureValid();
            DirectRefused(settings.Filename, readOnly: false).Should().BeTrue("the converter still holds shared admission");
            DirectRefused(settings.Filename, readOnly: true).Should().BeTrue("the converter still holds shared admission");
            admission.Dispose();
            DirectRefused(settings.Filename, readOnly: false).Should().BeFalse("closing the converter releases admission");
            File.Delete(candidate);
        }

        // Windows: an opener between taking Pending and taking Admission refuses the conversion, which
        // keeps the converter's shared admission. Linux and macOS convert in place and never use Pending.
        [Theory]
        [InlineData("offline")] [InlineData("replacement")] [InlineData("probe")]
        public void Opener_inside_its_admission_refuses_a_conversion_on_windows_only(string conversion)
        {
            var settings = new EngineSettings { Filename = Filename, SharedOneFile = true };
            var candidate = Filename + ".candidate";
            File.Copy(Filename, candidate);
            using var admission = NativeAdmission.Open(settings, true);
            using (var opener = new DatabaseFileLock(settings.Filename, false, false))
            {
                opener.Lock(DatabaseFileLock.Pending, exclusive: false);
                var converted = false;
                NativeAdmission.ConversionWindow = _ => converted = true;
                Action convert = conversion == "offline"
                    ? () => { using var path = NativeAdmission.EnterPath(settings.Filename); using var exclusive = admission.ExclusiveOffline(); }
                    : () => { using var replacement = NativeAdmission.LockReplacement(settings, candidate); };
                try
                {
                    if (conversion == "probe")
                    {
                        using var path = NativeAdmission.EnterPath(settings.Filename);
                        admission.TryProbeExclusive().Should().Be(!DatabaseFileIdentity.Windows);
                        converted.Should().Be(!DatabaseFileIdentity.Windows);
                    }
                    else if (DatabaseFileIdentity.Windows)
                    {
                        convert.Should().Throw<IOException>().Which.HResult.Should().Be(unchecked((int)0x80070021));
                        converted.Should().BeFalse("the converter never drops Admission while an admission is in progress");
                    }
                    else
                    {
                        convert();
                        converted.Should().BeTrue();
                    }
                }
                finally { NativeAdmission.ConversionWindow = null; }
            }
            admission.EnsureValid();
            DirectRefused(settings.Filename, readOnly: false).Should().BeTrue("the converter still holds shared admission");
            admission.Dispose();
            DirectRefused(settings.Filename, readOnly: false).Should().BeFalse();
            File.Delete(candidate);
        }

        // Exactly the native steps of a Direct open in another process (NativeAdmission.Open, shared: false).
        private static bool DirectRefused(string filename, bool readOnly)
        {
            using var file = new DatabaseFileLock(filename, readOnly, false, filename);
            try { file.Admit(false); return false; }
            catch (IOException) { return true; }
        }

        public void Dispose() => Directory.Delete(_directory, true);
    }
}
#endif
