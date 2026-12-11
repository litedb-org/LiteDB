#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A commit by another process that lands inside the drain of an idle participant must
    /// not be left to nobody (S1 hand-over, design v2.1 sections 3.5 and 4.3), and Shared
    /// linger off runs none of the new steps.
    /// </summary>
    [Collection("SharedOneFileRegistry")]
    public sealed class SharedLingerDrainRaces_Tests : SharedLingerDutyFixture
    {
        private SharedMemoryReaderTable Idle(bool readOnly = false)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            SharedMemoryReaderTable table;
            using (var db = new LiteDatabase(Connection(Lingering, readOnly)))
            {
                table = Engine(db).MappedReaderTable;
                Docs(db).Should().Equal("1=saved");
            }
            table.Idle.Should().BeTrue();
            return table;
        }

        /// <summary>Another process commits row 2 and leaves completely; it cannot truncate next to us.</summary>
        private void CommitElsewhereAndLeave()
        {
            var peer = StartPeer(0);
            peer.Do("open");
            peer.Do("write:2");
            peer.Do("close").Should().NotBe("closed:0", "we are attached, so the other process could not truncate");
            peer.Exit();
        }

        // After the drain validated its stamp and before its final close became exclusive.
        // Failing-first on S1: the drain retired the authority without opening storage.
        [OneFileFact]
        public void Commit_elsewhere_after_the_drain_validated_is_finished_by_that_drain()
        {
            var table = Idle();
            var raced = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                // "validate" follows the probe of the files: this validation still finds them unchanged.
                if (stage != "validate" || raced) return;
                raced = true;
                CommitElsewhereAndLeave();
            };
            LiteDatabase.ReleaseIdle(Filename);
            SharedIdleStamp.IdleStampStage = null;
            raced.Should().BeTrue();
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue("nobody else is attached: the WAL is this drain's to finish");
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // S1 hand-over point 2: between the drain's word check and its probe of the files.
        // Failing-first on S1 (with the stage added): classified foreign, WAL left behind.
        [OneFileFact]
        public void Commit_elsewhere_during_the_drain_validation_is_finished_by_that_drain()
        {
            var table = Idle();
            var raced = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                if (stage != "probing" || raced) return;
                raced = true;
                CommitElsewhereAndLeave();
            };
            LiteDatabase.ReleaseIdle(Filename);
            SharedIdleStamp.IdleStampStage = null;
            raced.Should().BeTrue();
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue("a coordinated commit is finished through final close, not left behind");
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // The probe itself fails after the commit landed: still coordinated, never left behind.
        [OneFileFact]
        public void Probe_failure_during_a_raced_commit_is_still_coordinated()
        {
            var table = Idle();
            var raced = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                if (stage != "validate" || raced) return;
                raced = true;
                CommitElsewhereAndLeave();
                throw new IOException("injected probe failure");
            };
            LiteDatabase.ReleaseIdle(Filename);
            SharedIdleStamp.IdleStampStage = null;
            raced.Should().BeTrue();
            table.Closed.Should().BeTrue();
            LogEmpty.Should().BeTrue();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // The same race with the other process still attached: the duty moves to it.
        [OneFileFact]
        public void Commit_elsewhere_during_the_drain_validation_by_a_process_that_stays_is_its_own_duty()
        {
            var table = Idle();
            var events = Listen();
            var peer = StartPeer(Lingering);
            var raced = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                if (stage != "probing" || raced) return;
                raced = true;
                peer.Do("open");
                peer.Do("write:2");
            };
            var sweeps = SweepStages(() => LiteDatabase.ReleaseIdle(Filename));
            SharedIdleStamp.IdleStampStage = null;
            raced.Should().BeTrue();
            table.Closed.Should().BeTrue();
            // Coordinated, not alone: the sweep ran and stopped at the attached process.
            sweeps.Should().Equal("detached", "bootstrap", "peer");
            LogEmpty.Should().BeFalse();
            events.Skips(Filename).Should().BeEmpty("the commits in the WAL are another process's, and that process is attached");
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // A commit that is still in flight: its pages are in the WAL, its version is not published yet.
        [OneFileFact]
        public void Commit_in_flight_elsewhere_during_the_drain_validation_is_coordinated()
        {
            var table = Idle();
            var peer = StartPeer(Lingering);
            var raced = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                if (stage != "probing" || raced) return;
                raced = true;
                peer.Do("open");
                peer.Do("hold:crash:wal-after-durable-flush");
                peer.Send("write:2");
                peer.Reply("at:wal-after-durable-flush");
            };
            var sweeps = SweepStages(() => LiteDatabase.ReleaseIdle(Filename));
            SharedIdleStamp.IdleStampStage = null;
            raced.Should().BeTrue();
            table.Closed.Should().BeTrue();
            // The words had not moved yet; the writer that owns the tenure explains the WAL content.
            sweeps.Should().Equal("detached", "bootstrap", "peer");
            peer.Send("continue");
            peer.Reply("write:2");
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
            DataFileAlone().Should().Equal("1=saved", "2=peer");
        }

        // A foreign change stays foreign: the reclassification needs a coordinated writer.
        [OneFileFact]
        public void Foreign_wal_appearing_during_the_drain_validation_is_never_opened() => ForeignWalAppearing(readOnly: false);

        // A read-only participant that drains over foreign files is not "the last leaver" of them.
        [OneFileFact]
        public void Foreign_wal_appearing_is_not_reported_by_a_read_only_participant() => ForeignWalAppearing(readOnly: true);

        private void ForeignWalAppearing(bool readOnly)
        {
            var table = Idle(readOnly);
            var events = Listen();
            var final = new List<string>();
            SharedMemoryFinalClose.FinalCloseStage = stage => final.Add(stage);
            var raced = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                if (stage != "probing" || raced) return;
                raced = true;
                File.WriteAllBytes(Log, new byte[8192]);
            };
            var sweeps = SweepStages(() => LiteDatabase.ReleaseIdle(Filename));
            SharedIdleStamp.IdleStampStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            raced.Should().BeTrue();
            table.Closed.Should().BeTrue();
            final.Should().NotContain("exclusive", "a foreign drain never reaches final close");
            sweeps.Should().BeEmpty("a foreign drain does not sweep");
            events.Skips(Filename).Should().BeEmpty("foreign files are not this participant's to finish");
            events.For(Filename).Should().BeEmpty();
            new FileInfo(Log).Length.Should().Be(8192);
        }

        // After a validation that still matched: content that appears with unmoved content words was
        // put there by no coordinated writer. The drain retires, opens nothing and reports nothing.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Foreign_wal_appearing_after_the_drain_validated_is_neither_opened_nor_reported(bool readOnly)
        {
            var table = Idle(readOnly);
            var events = Listen();
            var final = new List<string>();
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                final.Add(stage);
                if (stage == "begin") File.WriteAllBytes(Log, new byte[8192]);
            };
            LiteDatabase.ReleaseIdle(Filename);
            SharedMemoryFinalClose.FinalCloseStage = null;
            table.Closed.Should().BeTrue();
            final.Should().Contain("retired").And.NotContain("write");
            events.Skips(Filename).Should().BeEmpty();
            events.For(Filename).Should().BeEmpty();
            new FileInfo(Log).Length.Should().Be(8192);
        }

        // Review F-B: a writer that holds the tenure and commits nothing does not turn a foreign
        // overwrite into a coordinated change. Failing-first on b39f7e22f: the drain opened a
        // writable core over the foreign file and retired the authority.
        [OneFileFact]
        public void Foreign_overwrite_next_to_a_writer_that_commits_nothing_is_never_opened() => ForeignOverwriteNextToAWriter(readOnly: false);

        // The same for a read-only participant, which must not report itself as the last leaver of foreign files.
        [OneFileFact]
        public void Foreign_overwrite_next_to_a_writer_is_neither_opened_nor_reported_by_a_read_only_participant() => ForeignOverwriteNextToAWriter(readOnly: true);

        private void ForeignOverwriteNextToAWriter(bool readOnly)
        {
            var table = Idle(readOnly);
            var other = Path.Combine(_directory, "other.db");
            using (var foreign = new LiteDatabase(other)) foreign.GetCollection("docs").Insert(Row(9, "foreign"));
            var replacement = File.ReadAllBytes(other);
            var peer = StartPeer(0);
            var events = Listen();
            var final = new List<string>();
            bool? overwritten = null;
            var writing = false;
            SharedIdleStamp.IdleStampStage = (stage, _) =>
            {
                if (stage == "probing" && overwritten == null)
                {
                    try
                    {
                        // In place: the same file identity, another database.
                        using var stream = new FileStream(Filename, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        stream.SetLength(0);
                        stream.Write(replacement, 0, replacement.Length);
                        stream.Flush(true);
                        overwritten = true;
                    }
                    catch (Exception error) when (WindowsFileRelease.IsWindows && (error is IOException || error is UnauthorizedAccessException))
                    {
                        overwritten = false;
                    }
                }
                // The probe has seen the difference. Now another process holds the writer and commits nothing.
                if (stage != "validate" || writing || overwritten != true) return;
                writing = true;
                peer.Do("open");
                peer.Do("begin");
            };
            SharedMemoryFinalClose.FinalCloseStage = stage =>
            {
                final.Add(stage);
                if (stage != "begin" || !writing) return;
                writing = false;
                peer.Do("rollback");
                peer.Do("close");
                peer.Exit();
                // A foreign WAL on top, for the participant that would otherwise report itself as
                // the last leaver of WAL content: foreign files are reported by nobody.
                if (readOnly) File.WriteAllBytes(Log, new byte[8192]);
            };
            var sweeps = SweepStages(() => LiteDatabase.ReleaseIdle(Filename));
            SharedIdleStamp.IdleStampStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            table.Closed.Should().BeTrue();
            if (overwritten != true) return; // Windows refused the overwrite itself.
            final.Should().Contain("exclusive", "the drain was alone by the time it closed");
            final.Should().NotContain("write", "no content word moved: the difference is foreign and storage is never opened");
            final.Should().NotContain("retired", "a foreign drain leaves the authority as it is");
            sweeps.Should().BeEmpty();
            events.Skips(Filename).Should().BeEmpty();
            events.For(Filename).Should().BeEmpty();
            if (readOnly) new FileInfo(Log).Length.Should().Be(8192);
            File.ReadAllBytes(Filename).Should().Equal(replacement);
        }

        // I10: with Shared linger off none of the new steps runs, alone or next to another process.
        [OneFileTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void Linger_off_runs_no_idle_checkpoint_and_no_sweep(bool withPeer)
        {
            using (var seed = new LiteDatabase(Connection(0))) seed.GetCollection("docs").Insert(Row(1));
            var events = Listen();
            Peer peer = null;
            if (withPeer)
            {
                peer = StartPeer(0);
                peer.Do("open");
                peer.Do("read");
            }
            var before = LiteDB.Utils.Reachability.Snapshot();
            long Hits(string marker) => LiteDB.Utils.Reachability.Snapshot().TryGetValue(marker, out var now)
                ? now - (before.TryGetValue(marker, out var then) ? then : 0) : 0;
            SharedMemoryReaderTable table = null;
            List<string> sweeps = null;
            var idle = IdleStages(() => sweeps = SweepStages(() =>
            {
                using (var db = new LiteDatabase(Connection(0)))
                {
                    table = Engine(db).MappedReaderTable;
                    db.GetCollection("docs").Insert(Row(2));
                }
                using (var db = new LiteDatabase(Connection(0))) Docs(db).Should().Equal("1=saved", "2=saved");
            }));
            idle.Should().BeEmpty();
            sweeps.Should().BeEmpty();
            Hits("fault-point:IdleCheckpointStage").Should().Be(0);
            Hits("fault-point:SweepStage").Should().Be(0);
            Hits("fault-point:IdleStampStage").Should().Be(0);
            events.For(Filename).Should().BeEmpty();
            events.Skips(Filename).Should().BeEmpty();
            table.Closed.Should().BeTrue();
            // What the last Dispose leaves is what it left before linger existed.
            LogEmpty.Should().Be(!withPeer);
            if (peer == null) return;
            peer.Do("close").Should().Be("closed:0");
            peer.Exit();
        }
    }
}
#endif
