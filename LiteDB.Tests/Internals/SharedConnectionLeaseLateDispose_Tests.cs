#if NET8_0_OR_GREATER
using System;
using System.Diagnostics;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    /// <summary>
    /// FR-FB-1: a second Dispose of a lingering Shared database, on another thread, waits at most
    /// DisposeCallWait (10 s) for the first release. Past that bound it must return without disposing
    /// the connection: the first release owns the outcome and may still park it, and another database
    /// may adopt the parked connection. The stage hooks hold the race window open.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedConnectionLeaseLateDispose_Tests : SharedLingerDutyFixture
    {
        private readonly ITestOutputHelper _output;
        public SharedConnectionLeaseLateDispose_Tests(ITestOutputHelper output) { _output = output; }

        [OneFileFact]
        public void Late_dispose_past_its_wait_leaves_the_connection_the_first_release_parks()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Equal("1=saved");
            var engine = Engine(db);
            var table = engine.MappedReaderTable;
            using var atParked = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Thread releaser = null;
            SharedMemoryReaderTable.ParkingStage = stage =>
            {
                // Only the first release, once the participant holds the connection in its slot.
                if (stage == "parked" && ReferenceEquals(Thread.CurrentThread, releaser)) { atParked.Set(); resume.Wait(TimeSpan.FromSeconds(25)); }
            };
            Exception firstError = null, secondError = null;
            try
            {
                releaser = new Thread(() => { try { db.Dispose(); } catch (Exception error) { firstError = error; } }) { IsBackground = true };
                releaser.Start();
                atParked.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue("the first Dispose parks the connection");
                var waited = Stopwatch.StartNew();
                try { db.Dispose(); } catch (Exception error) { secondError = error; }
                _output.WriteLine($"second Dispose returned after {waited.ElapsedMilliseconds} ms; error {secondError?.GetType().Name}");
                resume.Set();
                releaser.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
            }
            finally { SharedMemoryReaderTable.ParkingStage = null; resume.Set(); }
            _output.WriteLine($"first error {firstError?.GetType().Name}; parked connection disposed: {engine.Disposed}; still in the slot: {ReferenceEquals(table.ParkedConnection, engine)}; participant idle: {table.Idle}");
            secondError.Should().BeNull();
            firstError.Should().BeNull();
            engine.Disposed.Should().BeFalse("the late release must not dispose the connection the first release parks");
            // The next opener with equal settings adopts whatever is parked.
            string next;
            try
            {
                using var again = new LiteDatabase(Connection(Lingering));
                next = string.Join(",", Docs(again));
            }
            catch (Exception error) { next = error.GetType().Name + ": " + error.Message; }
            _output.WriteLine("next open: " + next);
            next.Should().Be("1=saved", "a new database opened after both Dispose calls returned must work");
        }

        [OneFileFact]
        public void Late_dispose_past_its_wait_leaves_a_connection_another_database_adopted()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Equal("1=saved");
            var engine = Engine(db);
            using var atStamped = new ManualResetEventSlim();
            using var resumeFirst = new ManualResetEventSlim();
            using var lateAtIdleStep = new ManualResetEventSlim();
            using var resumeLate = new ManualResetEventSlim();
            Thread releaser = null, late = null;
            SharedMemoryReaderTable.ParkingStage = stage =>
            {
                if (stage == "stamped" && ReferenceEquals(Thread.CurrentThread, releaser)) { atStamped.Set(); resumeFirst.Wait(TimeSpan.FromSeconds(25)); }
            };
            SharedEngine.IdleCheckpointStage = stage =>
            {
                // Reached only if the late release disposes the connection itself (the defect).
                if (ReferenceEquals(Thread.CurrentThread, late)) { lateAtIdleStep.Set(); resumeLate.Wait(TimeSpan.FromSeconds(25)); }
            };
            string adopted = null, afterLate = null;
            try
            {
                releaser = new Thread(() => { try { db.Dispose(); } catch (Exception) { } }) { IsBackground = true };
                releaser.Start();
                atStamped.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
                late = new Thread(() => { try { db.Dispose(); } catch (Exception) { } }) { IsBackground = true };
                late.Start();
                // The late release stops waiting after DisposeCallWait: it either returns (fixed) or
                // goes on to dispose the connection, held at its idle step (the defect).
                SpinWait.SpinUntil(() => lateAtIdleStep.IsSet || !late.IsAlive, TimeSpan.FromSeconds(15))
                    .Should().BeTrue("the late release gives up waiting for the first after DisposeCallWait");
                _output.WriteLine($"late release reached the idle step: {lateAtIdleStep.IsSet}");
                // The first release now parks the connection and returns.
                resumeFirst.Set();
                releaser.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                using (var other = new LiteDatabase(Connection(Lingering)))
                {
                    ReferenceEquals(Engine(other), engine).Should().BeTrue("the opener adopted the parked connection");
                    adopted = string.Join(",", Docs(other));
                    // The late release of the FIRST database continues.
                    resumeLate.Set();
                    late.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
                    try { afterLate = string.Join(",", Docs(other)); }
                    catch (Exception error) { afterLate = error.GetType().Name + ": " + error.Message; }
                }
            }
            finally { SharedMemoryReaderTable.ParkingStage = null; SharedEngine.IdleCheckpointStage = null; resumeFirst.Set(); resumeLate.Set(); }
            _output.WriteLine($"adopter before the late release: {adopted}; after: {afterLate}");
            adopted.Should().Be("1=saved");
            afterLate.Should().Be("1=saved", "a release of the first database must never dispose the connection the second database holds");
        }
    }
}
#endif
