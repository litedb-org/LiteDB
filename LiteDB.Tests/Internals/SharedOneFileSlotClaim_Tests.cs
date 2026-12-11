#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A slot claim next to a liveness probe. On Windows a probe can only test a byte range by
    /// taking it, so for a moment it holds a free slot's lock. A claimer must still get that slot:
    /// slot numbers stay stable and an opener at full-minus-one capacity is admitted. Each
    /// authority below has its own lock descriptions, so in-process they behave as processes.
    /// Linux and macOS probe by query; there the probe is made to take the range as on Windows
    /// (DatabaseFileLock.EmulateLockingProbe, on the probing thread only).
    /// </summary>
    public class SharedOneFileSlotClaim_Tests : IDisposable
    {
        private static readonly TimeSpan Long = TimeSpan.FromSeconds(30);
        private readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-shm-claim-" + Guid.NewGuid().ToString("N"));
        private readonly NativeAdmission _admission;
        private string Filename => Path.Combine(_directory, "test.db");

        public SharedOneFileSlotClaim_Tests()
        {
            Directory.CreateDirectory(_directory);
            using (var db = new LiteDatabase(new ConnectionString { Filename = Filename, Connection = ConnectionType.Direct }))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1 });
            _admission = NativeAdmission.Open(Settings(256), true);
        }

        public void Dispose()
        {
            _admission.Dispose();
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        private EngineSettings Settings(int processes) => new EngineSettings
        { Filename = Filename, SharedMode = true, SharedProcessCapacity = processes };

        private SharedMemoryAuthority Open(EngineSettings settings) =>
            SharedMemoryAuthority.Open(settings, _admission.Identity, _ => { });

        // A liveness probe of one slot, run by another participant on its own thread, stopped while
        // it holds the range it tests (only a probe that found the slot free holds it).
        private sealed class HeldProbe : IDisposable
        {
            internal readonly ManualResetEventSlim Holding = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            private readonly Thread _thread;
            internal bool? Live;
            internal Exception Failure;

            internal HeldProbe(SharedMemoryAuthority observer, int slot)
            {
                _thread = new Thread(() =>
                {
                    DatabaseFileLock.EmulateLockingProbe = true;
                    DatabaseFileLock.ProbeHeld = _ => { Holding.Set(); Release.Wait(Long); };
                    try { Live = observer.Locks.IsLive(slot); }
                    catch (Exception error) { Failure = error; }
                    finally
                    {
                        DatabaseFileLock.ProbeHeld = null;
                        DatabaseFileLock.EmulateLockingProbe = false;
                        Holding.Set();
                    }
                }) { IsBackground = true };
                _thread.Start();
                Holding.Wait(Long).Should().BeTrue();
                Live.Should().BeNull("the probe found the slot free and holds the range it tests");
            }

            internal bool Finish()
            {
                Release.Set();
                _thread.Join(Long).Should().BeTrue();
                Failure.Should().BeNull();
                return Live.Value;
            }

            public void Dispose()
            {
                Release.Set();
                _thread.Join(Long);
            }
        }

        // The claimer waits only for a probe (or a dying owner's lingering lock); resume the probe there.
        private static bool ReleaseProbeWhenTheClaimerWaits(HeldProbe probe, Action open)
        {
            var waited = false;
            SharedRangeLocks.LivenessWait = _ => { waited = true; probe.Release.Set(); };
            try { open(); }
            finally
            {
                SharedRangeLocks.LivenessWait = null;
                probe.Release.Set();
            }
            return waited;
        }

        [OneFileFact]
        public void Opener_at_full_minus_one_capacity_claims_the_free_slot_a_probe_is_testing()
        {
            var settings = Settings(2);
            using var first = Open(settings);
            first.Slot.Should().Be(0);
            using var probe = new HeldProbe(first, 1);
            SharedMemoryAuthority second = null;
            try
            {
                var waited = ReleaseProbeWhenTheClaimerWaits(probe, () => second = Open(settings));
                second.Slot.Should().Be(1, "the only free slot is admitted although a probe was testing it");
                waited.Should().BeTrue("the claimer owned the free slot and waited for the probe, not skipped it");
                probe.Finish().Should().BeFalse("the slot was free when it was tested");
                first.Locks.IsLive(1).Should().BeTrue("the new owner is live for every prober");
                second.Locks.IsLive(0).Should().BeTrue();
            }
            finally { second?.Dispose(); }
            first.Locks.IsLive(1).Should().BeFalse("a closed owner is not live");
        }

        // The slot of an owner that died (its locks gone, its ready mark left) is reclaimed by the next
        // claimant even while a probe tests it, so slot numbers do not move.
        [OneFileFact]
        public void Probe_testing_a_dead_owners_slot_does_not_move_the_next_claim()
        {
            var settings = Settings(3);
            using var first = Open(settings);
            var dead = Open(settings);
            dead.Slot.Should().Be(1);
            Die(dead);
            first.Locks.IsLive(1).Should().BeFalse("a dead owner is detected");
            first.Map.Load(SharedMemoryLayout.Blocks + first.Header.Stride).Should().Be(1, "death leaves the ready mark");
            using var probe = new HeldProbe(first, 1);
            SharedMemoryAuthority next = null;
            try
            {
                var waited = ReleaseProbeWhenTheClaimerWaits(probe, () => next = Open(settings));
                next.Slot.Should().Be(1, "the dead owner's slot is the lowest free one");
                waited.Should().BeTrue("the claimer owned the free slot and waited for the probe, not skipped it");
                probe.Finish().Should().BeFalse();
                first.Locks.IsLive(1).Should().BeTrue();
                first.Locks.IsLive(2).Should().BeFalse();
            }
            finally { next?.Dispose(); }
        }

        // Negative: a slot that is really owned is skipped at once, and a full map refuses at once.
        [OneFileFact]
        public void Owned_slots_are_skipped_without_waiting_and_a_full_map_still_refuses()
        {
            var settings = Settings(3);
            using var first = Open(settings);
            using var second = Open(settings);
            var waited = false;
            SharedRangeLocks.LivenessWait = _ => waited = true;
            try
            {
                var elapsed = Stopwatch.StartNew();
                using (var third = Open(settings))
                {
                    third.Slot.Should().Be(2);
                    Action full = () => { using var fourth = Open(settings); };
                    full.Should().Throw<IOException>().WithMessage("*capacity*");
                }
                elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
            }
            finally { SharedRangeLocks.LivenessWait = null; }
            waited.Should().BeFalse("owned slots are skipped, never waited for");
            first.Locks.IsLive(1).Should().BeTrue();
            second.Locks.IsLive(0).Should().BeTrue();
        }

        // A process killed in its slot: the OS drops its locks, its mapped ready mark stays.
        internal static void Die(SharedMemoryAuthority authority)
        {
            authority.Locks.Dispose();
            typeof(SharedMemoryAuthority).GetProperty(nameof(SharedMemoryAuthority.Slot), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SetValue(authority, -1);
            authority.Dispose();
        }
    }
}
#endif
