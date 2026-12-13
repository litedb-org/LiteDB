#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// The conditions under which the idle checkpoint is attempted (design v2.1 section 3.2),
    /// one test per condition: each fails when its condition is removed.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerIdleCheckpointConditions_Tests : SharedLingerDutyFixture
    {
        [OneFileFact]
        public void Open_result_means_no_checkpoint_is_attempted()
        {
            SharedMemoryReaderTable table = null;
            IBsonDataReader result = null;
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                // More rows than a buffered result holds: the result streams and stays open.
                db.GetCollection("docs").InsertBulk(Enumerable.Range(1, 150).Select(id => Row(id)));
                result = db.Execute("SELECT $ FROM docs");
                result.Read().Should().BeTrue();
                table.HasReaders.Should().BeTrue("the open result holds a reader generation");
                db.Dispose();
            });
            stages.Should().Equal("skip:not-due");
            result.Dispose();
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            using var cold = new LiteDatabase(Filename);
            Docs(cold).Should().HaveCount(150);
        }

        [OneFileFact]
        public void Empty_wal_means_no_checkpoint_is_attempted()
        {
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                db.Checkpoint();
                LogEmpty.Should().BeTrue();
            });
            stages.Should().Equal("skip:log-empty");
            table.Idle.Should().BeTrue();
        }

        [OneFileFact]
        public void Call_running_on_another_thread_means_no_checkpoint_is_attempted()
        {
            SharedMemoryReaderTable table = null;
            using var inside = new ManualResetEventSlim();
            using var proceed = new ManualResetEventSlim();
            IEnumerable<BsonDocument> Rows()
            {
                yield return Row(2);
                inside.Set();
                proceed.Wait(TimeSpan.FromSeconds(20));
            }
            Thread worker = null;
            using var decided = new ManualResetEventSlim();
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                worker = new Thread(() =>
                {
                    try { db.GetCollection("docs").InsertBulk(Rows()); }
                    catch (Exception) { /* Disposed under the call, as without linger. */ }
                });
                worker.Start();
                inside.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                var disposing = new Thread(() => db.Dispose());
                disposing.Start();
                // Dispose decides before it waits for the running call.
                decided.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                proceed.Set();
                disposing.Join();
            }, stage => { if (stage != "due") decided.Set(); });
            worker.Join();
            stages.Should().Equal("due", "skip:no-tenure");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
        }

        [OneFileFact]
        // Fix round after review r-linger-onp5 (F2): the last writable connection completes the data
        // file whether or not this process committed; here another process's commit.
        public void Request_that_committed_nothing_since_the_participant_became_active_completes_the_data_file()
        {
            SharedMemoryReaderTable table = null;
            // A write request: the participant goes idle and forgets that it committed.
            using (var db = new LiteDatabase(Connection(Lingering)))
            {
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
            }
            table.Idle.Should().BeTrue();
            var peer = StartPeer(0);
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                Engine(db).MappedReaderTable.Should().BeSameAs(table);
                // Another process commits next to us and leaves; it cannot truncate.
                peer.Do("open");
                peer.Do("write:2");
                peer.Do("close").Should().NotBe("closed:0");
                // A call that holds the writer tenure and commits nothing.
                db.UserVersion.Should().Be(0);
                Engine(db).Pin.Should().NotBeNull();
            });
            peer.Exit();
            stages.Should().Equal("due", "entered", "checkpointed");
            // The step finished the other process's commit in the tenure the call kept; clean, so it lingers.
            table.Idle.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        [OneFileFact]
        public void Writer_tenure_is_entered_only_while_nothing_runs_under_it_or_holds_it()
        {
            using var db = new LiteDatabase(Connection(Lingering));
            db.GetCollection("docs").Insert(Row(1));
            var pin = Engine(db).Pin;
            pin.Should().NotBeNull();
            // This thread owns the tenure, so an ordinary entry nests; the idle entry never does.
            pin.TryEnter().Should().BeTrue();
            pin.TryEnterIdle().Should().BeFalse("an operation is running under the tenure");
            pin.ToHold();
            pin.TryEnterIdle().Should().BeFalse("a reader or transaction holds the tenure");
            pin.Exit(hold: true);
            pin.TryEnterIdle().Should().BeTrue();
            pin.Exit(hold: false);
        }

        // An explicit transaction of the disposing thread itself (K8 covers another thread's).
        [OneFileFact]
        public void Open_transaction_of_the_disposing_thread_means_no_checkpoint_is_attempted()
        {
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                db.BeginTrans();
                db.GetCollection("docs").Insert(Row(2, "uncommitted"));
                db.Dispose();
            });
            stages.Should().Equal("due", "skip:no-tenure");
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved");
        }

        [OneFileFact]
        public void Damaged_authority_is_validated_before_the_checkpoint_and_reported()
        {
            var events = Listen();
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                db.GetCollection("docs").Insert(Row(1));
                // Not Ready: a writer must not publish through an authority that changed under it.
                table.Authority.Map.Store(SharedMemoryLayout.Control, 0);
                // The ordinary close reports the damage when it exits the writer, with and without
                // linger; the step before it must have validated and attempted nothing.
                Action dispose = () => db.Dispose();
                dispose.Should().Throw<System.IO.IOException>().WithMessage("Shared mapped authority changed or is damaged.");
            });
            stages.Should().Equal("due", "entered", "failed");
            events.For(Filename).Should().ContainSingle().Which.Type.Should().Be(typeof(System.IO.IOException).FullName);
            table.Idle.Should().BeFalse();
            LogEmpty.Should().BeFalse("nothing was checkpointed through the damaged authority");
            using var cold = new LiteDatabase(Filename);
            Docs(cold).Should().Equal("1=saved");
        }

        // Review F-C: "not alone" is attachment. The tenure pressure predicate answers another
        // question (who is owed the writer) and its policy changes on the phase 3 line; an idle
        // attached process exerts no pressure there and is still attached here.
        [OneFileFact]
        public void Attached_peer_is_decided_by_attachment_and_never_by_writer_pressure()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            using var db = new LiteDatabase(Connection(Lingering));
            Docs(db).Should().Equal("1=saved");
            var table = Engine(db).MappedReaderTable;
            var authority = table.Authority;
            // A queued writer request of this process is pressure on a tenure and nobody's attachment.
            using (authority.Requests.Enter())
            {
                authority.Requests.HasPressure(Environment.TickCount64).Should().BeTrue();
                table.HasAttachedPeer().Should().BeFalse();
            }
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("read").Should().Be("read:1");
            // The peer waits for nothing: no slot other than ours carries a request ticket.
            long[] Tickets() => Enumerable.Range(0, authority.Header.Processes).Where(slot => slot != authority.Slot)
                .Select(slot => authority.Map.Load(SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride + SharedMemoryLayout.TenureRequest)).ToArray();
            SpinWait.SpinUntil(() => Tickets().All(ticket => ticket == 0), TimeSpan.FromSeconds(10)).Should().BeTrue();
            table.HasAttachedPeer().Should().BeTrue("an attached process that asks for nothing is still attached");
            peer.Do("close");
            peer.Exit();
            SpinWait.SpinUntil(() => !table.HasAttachedPeer(), TimeSpan.FromSeconds(10)).Should().BeTrue();
        }

        // Review round 2: the scan covers every slot, the highest one included.
        [OneFileFact]
        public void Peer_in_the_highest_slot_is_attached()
        {
            var events = Listen();
            // The first opener fixes the capacity: two slots, ours and one more.
            var engine = new SharedEngine(new LiteDB.Engine.EngineSettings
            { Filename = Filename, SharedOneFile = true, SharedLinger = Lingering, SharedProcessCapacity = 2 });
            var db = new LiteDatabase(engine, disposeOnClose: false);
            var table = engine.MappedReaderTable;
            var authority = table.Authority;
            authority.Header.Processes.Should().Be(2);
            authority.Slot.Should().Be(0);
            db.GetCollection("docs").Insert(Row(1));
            table.HasAttachedPeer().Should().BeFalse();
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("read").Should().Be("read:1");
            authority.Map.Load(SharedMemoryLayout.Blocks + (long)(authority.Header.Processes - 1) * authority.Header.Stride)
                .Should().Be(1, "the peer claimed the last slot");
            table.HasAttachedPeer().Should().BeTrue();
            db.GetCollection("docs").Insert(Row(2));
            IdleStages(() => engine.Dispose()).Should().Equal("skip:peer");
            events.Skips(Filename).Should().Equal(SharedIdleSkip.PeerAttached);
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
        }

        // A process that died while attached leaves its slot marked Ready; only its lock says it is gone.
        [OneFileFact]
        public void Slot_of_a_dead_process_does_not_disable_the_idle_checkpoint()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            SharedMemoryReaderTable table = null;
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering));
                table = Engine(db).MappedReaderTable;
                var peer = StartPeer(0);
                peer.Do("open");
                peer.Do("read");
                peer.Kill(othersAttached: true);
                // Windows releases a dead process's byte-range locks a moment after it exits.
                SpinWait.SpinUntil(() => !table.HasAttachedPeer(), TimeSpan.FromSeconds(10)).Should().BeTrue();
                db.GetCollection("docs").Insert(Row(2));
            });
            stages.Should().Equal("due", "entered", "checkpointed");
            table.Idle.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved", "2=saved");
        }

        // A writer tenure that ended on its own (a sibling asked for the writer) drops its participant
        // reference on its holder thread, after it released the main mutex. Dispose of that
        // connection waits for it; otherwise the final close would run on the holder thread after the
        // last Dispose had returned. Failing-first on 92853eeb6: Dispose returned at once.
        // Phase 5 waits with linger on or off (SharedEngine.AwaitPinsReleased).
        [OneFileTheory]
        [InlineData(Lingering)]
        [InlineData(0)]
        public void Dispose_waits_for_a_tenure_of_its_own_that_is_still_releasing(int linger)
        {
            var reader = new LiteDatabase(Connection(linger));
            var writer = new LiteDatabase(Connection(linger));
            var table = Engine(writer).MappedReaderTable;
            writer.GetCollection("docs").Insert(Row(1));
            using var releasing = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            SharedMutexPin.TenureReleaseStage = () =>
            {
                if (releasing.IsSet) return;
                releasing.Set();
                resume.Wait(TimeSpan.FromSeconds(20));
            };
            try
            {
                // The read needs the writer: the writer connection's tenure ends for it and its holder stops in the hook.
                Docs(reader).Should().Equal("1=saved");
                releasing.Wait(TimeSpan.FromSeconds(20)).Should().BeTrue();
                var disposing = new Thread(() => writer.Dispose());
                disposing.Start();
                SpinWait.SpinUntil(() => (disposing.ThreadState & (System.Threading.ThreadState.WaitSleepJoin | System.Threading.ThreadState.Stopped)) != 0,
                    TimeSpan.FromSeconds(10)).Should().BeTrue();
                var returned = disposing.Join(TimeSpan.FromMilliseconds(300));
                resume.Set();
                disposing.Join(TimeSpan.FromSeconds(20)).Should().BeTrue();
                returned.Should().BeFalse("Dispose returns only after the connection's tenure has released its participant reference");
            }
            finally
            {
                resume.Set();
                SharedMutexPin.TenureReleaseStage = null;
            }
            // So the last connection's Dispose is the last reference, and the file is complete when it returns:
            // with linger on, its idle step (it takes the tenure again) completes it and the participant lingers.
            reader.Dispose();
            (linger == 0 ? table.Closed : table.Closed || table.Idle).Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved");
        }

        // K11 through the other re-entrant path: a ReadTransform runs inside a retained result's read.
        [OneFileFact]
        public void Dispose_from_a_read_transform_attempts_nothing()
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            SharedEngine engine = null;
            var dispose = false;
            var settings = new LiteDB.Engine.EngineSettings
            {
                Filename = Filename, SharedOneFile = true, SharedLinger = Lingering,
                ReadTransform = (collection, value) =>
                {
                    if (dispose)
                    {
                        dispose = false;
                        engine.Dispose();
                    }
                    return value;
                }
            };
            engine = new SharedEngine(settings);
            SharedMemoryReaderTable table = engine.MappedReaderTable;
            var stages = IdleStages(() =>
            {
                using var db = new LiteDatabase(engine, disposeOnClose: false);
                db.GetCollection("docs").Insert(Row(2));
                dispose = true;
                try { db.GetCollection("docs").FindAll().ToArray(); }
                catch (Exception) { /* The outer read's fate is the one it has without linger. */ }
            });
            dispose.Should().BeFalse("the transform ran and disposed the connection");
            // The read whose transform this is holds an open result, so the checkpoint is not even
            // due; the re-entrancy guard would refuse next.
            stages.Should().Equal("skip:not-due");
            SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
            using var cold = new LiteDatabase(Filename);
            Docs(cold).Should().Equal("1=saved", "2=saved");
        }

        [OneFileFact]
        public void Reader_pin_without_writer_tenure_is_never_entered()
        {
            using var mutex = SharedMutexFactory.Create("lpin-" + Guid.NewGuid().ToString("N"));
            using var turn = SharedMutexFactory.Create("lpin-turn-" + Guid.NewGuid().ToString("N"));
            var pin = SharedMutexPin.Acquire(mutex, new SharedMutexTurnstile(turn), () => false, (_, __) => { },
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
            try
            {
                pin.MarkReady(TimeSpan.Zero);
                pin.Exit(hold: false);
                pin.IsIdle.Should().BeTrue();
                // Leave again before asserting: an entered operation would keep the holder from ending.
                var entered = pin.TryEnterIdle();
                if (entered) pin.Exit(hold: false);
                entered.Should().BeFalse("only a writer tenure can carry the idle checkpoint");
                pin.TryEnter().Should().BeTrue("the pin itself is usable");
                pin.Exit(hold: false);
            }
            finally
            {
                pin.RequestRelease(force: true);
                pin.WaitReleased();
            }
        }

        [OneFileFact]
        public void Legacy_shared_and_read_only_connections_have_no_idle_step()
        {
            var events = Listen();
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var legacy = Connection(Lingering);
            legacy.SharedOneFile = false;
            IdleStages(() =>
            {
                using var db = new LiteDatabase(legacy);
                db.GetCollection("docs").Insert(Row(2));
            }).Should().BeEmpty();
            IdleStages(() =>
            {
                using var db = new LiteDatabase(Connection(Lingering, readOnly: true));
                Docs(db).Should().Equal("1=saved", "2=saved");
            }).Should().Equal("skip:not-due");
            events.For(Filename).Should().BeEmpty();
        }
    }
}
#endif
