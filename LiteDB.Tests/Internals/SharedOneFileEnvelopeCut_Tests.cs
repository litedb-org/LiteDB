#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using Xunit;
using LiteDB.Tests;

namespace LiteDB.Internals
{
    // w1-04-01: a first initializer killed inside an envelope copy. Publication zeroes the map,
    // writes envelope A, then copies it to B; a cut inside either copy leaves one complete copy
    // (or none) and one partial copy of it. Exclusive DMS + bootstrap must reset that state.
    public class SharedOneFileEnvelopeCut_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-shm-envelope-cut-" + Guid.NewGuid().ToString("N"));
        private string Filename => Path.Combine(_directory, "test.db");
        private string Authority => SharedMemoryAuthority.PathFor(Filename);

        public SharedOneFileEnvelopeCut_Tests()
        {
            Directory.CreateDirectory(_directory);
            using var db = new LiteDatabase(Filename);
            db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "acknowledged" });
            db.GetCollection("docs").EnsureIndex("value");
            db.GetCollection("unrelated").Insert(new BsonDocument { ["_id"] = 7, ["payload"] = new string('z', 20000) });
        }

        private static readonly int[] Prefixes = { 1, 7, 8, 48, 64, 80, 112, 143, 144, 223, 224, 225, 240, 255 };
        public static IEnumerable<object[]> Cuts =>
            new[] { "a", "b" }.SelectMany(copy => Prefixes.Select(prefix => new object[] { copy, prefix }));

        private EngineSettings Settings() => new EngineSettings { Filename = Filename, SharedMode = true };

        private SharedMemoryAuthority Open(EngineSettings settings, NativeAdmission admission, Action validate = null) =>
            SharedMemoryAuthority.Open(settings, admission.Identity,
                validate ?? (() => SharedOneFileBootstrap_Tests.Validate(settings, admission)));

        private (byte[] A, byte[] B) Envelopes()
        {
            var bytes = MappedPlatformTestNative.ReadAllBytes(Authority);
            return (bytes.Take(SharedMemoryLayout.EnvelopeBytes).ToArray(),
                bytes.Skip(SharedMemoryLayout.Page).Take(SharedMemoryLayout.EnvelopeBytes).ToArray());
        }

        // Dies inside the copy: "a" keeps only A's first bytes with B still zero, "b" keeps a
        // complete A and only B's first bytes. The rest of each copy is the zeroed map.
        private static bool CutInsideEnvelope(Action opening, string copy, int prefix)
        {
            SharedMemoryMap map = null;
            SharedMemoryAuthority.MapFile = (file, size) => map = new SharedMemoryMap(file, size);
            var published = false;
            var reused = false;
            SharedMemoryAuthority.BootstrapStage = stage =>
            {
                // A "b" cut that left B equal to A (A's bytes after the prefix are zero) is a complete
                // copy: the next opener reuses the pair and passes "envelope-b" only. Die there, before
                // its storage validation; reusing a torn copy is a bug and fails the expectation below.
                if (stage == "envelope-b" && !published)
                {
                    if (!map.Read(SharedMemoryLayout.Page, SharedMemoryLayout.EnvelopeBytes)
                            .SequenceEqual(map.Read(0, SharedMemoryLayout.EnvelopeBytes)))
                        throw new IOException("reused a torn envelope");
                    reused = true;
                    throw new IOException("injected envelope cut");
                }
                if (stage != "envelope-a") return;
                published = true;
                var a = map.Read(0, SharedMemoryLayout.EnvelopeBytes);
                if (copy == "a") map.Zero(prefix, SharedMemoryLayout.EnvelopeBytes - prefix);
                else map.Write(SharedMemoryLayout.Page, a.Take(prefix).ToArray());
                throw new IOException("injected envelope cut");
            };
            try { opening.Should().Throw<IOException>().WithMessage("injected envelope cut"); }
            finally
            {
                SharedMemoryAuthority.MapFile = null;
                SharedMemoryAuthority.BootstrapStage = null;
            }
            return reused;
        }

        [OneFileTheory]
        [MemberData(nameof(Cuts))]
        public void Byte_prefix_cut_inside_an_envelope_copy_resets_under_exclusive_dms_then_reuses(string copy, int prefix)
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            for (var repeat = 0; repeat < 2; repeat++)
            {
                // The second death interrupts the recovery of the first.
                CutInsideEnvelope(() => { using var authority = Open(settings, admission); }, copy, prefix);
                var (a, b) = Envelopes();
                if (copy == "b")
                {
                    SharedMemoryEnvelope.Decode(a, Filename, admission.Identity).HasValidChecksum().Should().BeTrue();
                    // B is A's prefix and the zeroed map: equal to A only when A ends in zeros.
                    b.Take(prefix).Should().Equal(a.Take(prefix));
                    SharedMemoryEnvelope.IsZero(b.Skip(prefix).ToArray()).Should().BeTrue();
                }
                else
                {
                    SharedMemoryEnvelope.IsZero(b).Should().BeTrue();
                    SharedMemoryEnvelope.IsZero(a.Skip(prefix).ToArray()).Should().BeTrue();
                }
            }
            var validations = 0;
            Guid recovered;
            using (var authority = Open(settings, admission, () => { validations++; SharedOneFileBootstrap_Tests.Validate(settings, admission); }))
            {
                authority.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
                recovered = authority.Header.Authority;
                var (a, b) = Envelopes();
                b.Should().Equal(a);
                SharedMemoryEnvelope.Decode(a, Filename, admission.Identity).Authority.Should().Be(recovered);
            }
            validations.Should().Be(1);
            using (var reused = Open(settings, admission)) reused.Header.Authority.Should().Be(recovered);
            SharedOneFileBootstrap_Tests.Validate(settings, admission);
        }

        // The in-process form of the complete-B case below: B is completed after the first cut, the
        // second cut lands in the reuse validation, and the next open validates once and recovers.
        [OneFileFact]
        public void Cut_after_envelope_b_became_complete_interrupts_reuse_and_recovers()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            CutInsideEnvelope(() => { using var authority = Open(settings, admission); }, "b", 255).Should().BeFalse();
            var (a, _) = Envelopes();
            using (var file = new FileStream(Authority, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            using (var map = new SharedMemoryMap(file, file.Length))
                map.Write(SharedMemoryLayout.Page + 255, new[] { a[255] });
            CutInsideEnvelope(() => { using var authority = Open(settings, admission); }, "b", 255)
                .Should().BeTrue("two equal valid copies are reused, not reset");
            var validations = 0;
            using (var authority = Open(settings, admission, () => { validations++; SharedOneFileBootstrap_Tests.Validate(settings, admission); }))
            {
                authority.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
                var (ra, rb) = Envelopes();
                rb.Should().Equal(ra);
            }
            validations.Should().Be(1);
        }

        [OneFileTheory]
        [InlineData(1)] [InlineData(224)] [InlineData(255)]
        public async Task Process_death_inside_envelope_b_recovers_after_repeated_death(int prefix)
        {
            for (var repeat = 0; repeat < 2; repeat++)
            {
                using var child = new MvccProcess("one-file-bootstrap-cut", Filename, null, "envelope-b@" + prefix);
                await child.Expect("ready");
                await child.Kill();
            }
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            using var recovered = Open(settings, admission);
            recovered.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
            var (a, b) = Envelopes();
            b.Should().Equal(a);
        }

        // A cut after B's first 255 bytes leaves B equal to A whenever A's last (hash) byte is zero,
        // which a random authority gives about once in 256 runs: the "partial" copy is complete. The
        // next opener then finds two equal valid copies of a publication that never became Ready and
        // takes the reuse path, which writes no envelope and still validates storage before Ready.
        // Here B is completed after the first death, so that path is taken every time; the second
        // death interrupts the reuse validation and the next open still recovers.
        [OneFileFact]
        public async Task Process_death_after_envelope_b_became_complete_recovers_through_reuse()
        {
            using (var child = new MvccProcess("one-file-bootstrap-cut", Filename, null, "envelope-b@255"))
            {
                await child.Expect("ready");
                await child.Kill();
            }
            var (a, b) = Envelopes();
            b.Take(255).Should().Equal(a.Take(255));
            using (var file = new FileStream(Authority, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            using (var map = new SharedMemoryMap(file, file.Length))
                map.Write(SharedMemoryLayout.Page + 255, new[] { a[255] });
            (a, b) = Envelopes();
            b.Should().Equal(a, "B is complete, yet the publication never became Ready");
            using (var child = new MvccProcess("one-file-bootstrap-cut", Filename, null, "envelope-b@255"))
            {
                // The reuse path's interruption point, before its storage validation.
                await child.Expect("ready");
                await child.Kill();
            }
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            using var recovered = Open(settings, admission);
            recovered.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
            (a, b) = Envelopes();
            b.Should().Equal(a);
            SharedOneFileBootstrap_Tests.Validate(settings, admission);
        }

        [OneFileFact]
        public void Conflicting_unexplained_unknown_or_live_partial_copies_still_refuse_without_mutation()
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            byte[] valid;
            using (var authority = Open(settings, admission)) valid = authority.Map.Read(0, SharedMemoryLayout.EnvelopeBytes);
            var other = SharedMemoryEnvelope.Create(settings, admission.Identity).Bytes;
            // Byte 99 lies in the identity hash, which differs per file. Flipping its low bit turned
            // a 1 into 0 about once in 256 runs, which leaves A's first 99 bytes and zeros: a genuine
            // cut of B that the repair rightly accepts. Use a nonzero byte A does not have instead.
            var unexplained = valid.Take(100).ToArray();
            unexplained[99] = (byte)(valid[99] == 0xff ? 0x01 : valid[99] + 1);
            unexplained[99].Should().NotBe(0, "the written prefix must end at the unexplained byte");
            IsCutOf(valid, unexplained).Should().BeFalse("B must hold a byte A does not explain");
            var unknown = (byte[])valid.Clone();
            unknown[8] ^= 4; // ABI major, re-hashed: a complete copy this build cannot read
            Buffer.BlockCopy(SharedMemoryEnvelope.Hash(unknown.Take(SharedMemoryEnvelope.HashOffset).ToArray()), 0,
                unknown, SharedMemoryEnvelope.HashOffset, 32);
            var cases = new (byte[] A, byte[] B, string Message)[]
            {
                (valid, other, "*disagree*"),                                // two valid authorities
                (valid, unexplained, "*"),                                   // a byte A does not explain
                (unknown, unknown.Take(100).ToArray(), "*ABI*"),             // unknown required semantics
                (unknown.Take(100).ToArray(), new byte[SharedMemoryLayout.EnvelopeBytes], "*ABI*"), // partial unknown copy
            };
            foreach (var (a, b, message) in cases)
            {
                Write(a, b);
                var before = MappedPlatformTestNative.ReadAllBytes(Authority);
                var executed = false;
                Action open = () => { using var authority = Open(settings, admission, () => executed = true); };
                open.Should().Throw<IOException>().WithMessage(message);
                executed.Should().BeFalse();
                MappedPlatformTestNative.ReadAllBytes(Authority).Should().Equal(before);
            }
            // A partial copy beside a surviving participant is never reset.
            Write(valid, valid);
            using (var live = Open(settings, admission))
            {
                live.Map.Write(SharedMemoryLayout.Page, new byte[SharedMemoryLayout.EnvelopeBytes]);
                live.Map.Write(SharedMemoryLayout.Page, valid.Take(224).ToArray());
                var before = MappedPlatformTestNative.ReadAllBytes(Authority);
                var executed = false;
                Action attach = () => { using var authority = Open(settings, admission, () => executed = true); };
                attach.Should().Throw<IOException>();
                executed.Should().BeFalse();
                MappedPlatformTestNative.ReadAllBytes(Authority).Should().Equal(before);
                live.Map.Write(SharedMemoryLayout.Page, valid);
            }
            using var recovered = Open(settings, admission);
            recovered.Map.Load(SharedMemoryLayout.Control).Should().Be(1);
        }

        // B1-15-01: only a contiguous written prefix of what this build writes is an interrupted
        // publication. Sparse, gapped or magic-less images are unknown input: preserved, refused.
        [OneFileTheory]
        [InlineData("only-byte-16")]
        [InlineData("prefix-without-magic")]
        [InlineData("prefix-with-a-magic-gap")]
        [InlineData("prefix-with-foreign-namespace-byte")]
        [InlineData("copy-without-magic-beside-valid")]
        [InlineData("only-byte-16-beside-valid")]
        public void Sparse_or_non_prefix_images_are_preserved_and_refused(string variant)
        {
            var settings = Settings();
            using var admission = NativeAdmission.Open(settings, true);
            byte[] valid;
            using (var authority = Open(settings, admission)) valid = authority.Map.Read(0, SharedMemoryLayout.EnvelopeBytes);
            var zero = new byte[SharedMemoryLayout.EnvelopeBytes];
            byte[] Prefix(int count) { var bytes = new byte[SharedMemoryLayout.EnvelopeBytes]; Array.Copy(valid, bytes, count); return bytes; }
            var image = Prefix(160);
            (byte[] A, byte[] B) pair;
            switch (variant)
            {
                case "only-byte-16":
                    var sparse = new byte[SharedMemoryLayout.EnvelopeBytes];
                    sparse[16] = 0xff;
                    pair = (sparse, zero);
                    break;
                case "prefix-without-magic":
                    Array.Clear(image, 0, 8);
                    pair = (image, zero);
                    break;
                case "prefix-with-a-magic-gap":
                    image[3] = 0;
                    pair = (image, zero);
                    break;
                case "prefix-with-foreign-namespace-byte":
                    image[120] ^= 0x10;
                    pair = (image, zero);
                    break;
                case "copy-without-magic-beside-valid":
                    var copy = (byte[])valid.Clone();
                    Array.Clear(copy, 0, 8);
                    pair = (valid, copy);
                    break;
                default:
                    var lone = new byte[SharedMemoryLayout.EnvelopeBytes];
                    var at = Enumerable.Range(16, 20).First(i => valid[i] != 0);
                    lone[at] = valid[at];
                    pair = (valid, lone);
                    break;
            }
            for (var repeat = 0; repeat < 2; repeat++)
            {
                Write(pair.A, pair.B);
                var before = MappedPlatformTestNative.ReadAllBytes(Authority);
                var executed = false;
                Action open = () => { using var authority = Open(settings, admission, () => executed = true); };
                open.Should().Throw<IOException>();
                executed.Should().BeFalse();
                MappedPlatformTestNative.ReadAllBytes(Authority).Should().Equal(before);
            }
        }

        // Independent of the product predicate: a copy is a cut of another when everything up to
        // its last nonzero byte equals the other copy.
        private static bool IsCutOf(byte[] complete, byte[] partial)
        {
            var written = Array.FindLastIndex(partial, b => b != 0) + 1;
            return partial.Take(written).SequenceEqual(complete.Take(written));
        }

        private void Write(byte[] a, byte[] b)
        {
            using var file = new FileStream(Authority, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var map = new SharedMemoryMap(file, file.Length);
            map.Zero(0, 2 * SharedMemoryLayout.Page);
            map.Write(0, a);
            map.Write(SharedMemoryLayout.Page, b);
        }

        public void Dispose()
        {
            SharedMemoryAuthority.BootstrapStage = null;
            SharedMemoryAuthority.MapFile = null;
            Directory.Delete(_directory, true);
        }
    }
}
#endif
