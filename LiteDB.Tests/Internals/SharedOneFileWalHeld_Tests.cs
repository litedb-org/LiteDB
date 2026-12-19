#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A reader that never releases its snapshot lets the WAL grow; writers continue. The one
    /// thing the application gets is event 4 of the LiteDB.Shared event source.
    /// </summary>
    [Collection("SharedOneFilePublication")]
    public class SharedOneFileWalHeld_Tests
    {
        private const long T = 8192L * 1000;

        [Theory]
        // Below four checkpoint sizes, or without a checkpoint size, nothing is reported.
        [InlineData(4 * T - 1, T, 0, 0, false)]
        [InlineData(100 * T, 0, 0, 0, false)]
        [InlineData(4 * T, T, 0, 0, true)]
        // Again only when it has doubled or a minute has passed.
        [InlineData(8 * T - 1, T, 4 * T, 59_999, false)]
        [InlineData(8 * T, T, 4 * T, 0, true)]
        [InlineData(4 * T + 1, T, 4 * T, 60_000, true)]
        // A WAL smaller than the reported one was emptied in between: a new episode.
        [InlineData(4 * T, T, 9 * T, 5, true)]
        [InlineData(3 * T, T, 9 * T, 5, false)]
        public void Report_is_due_at_four_checkpoint_sizes_then_at_each_doubling_or_minute(
            long wal, long checkpoint, long reported, long sinceReport, bool due)
        {
            SharedWalReport.Due(wal, checkpoint, reported, sinceReport).Should().Be(due);
        }

        [OneFileTheory]
        [InlineData(true)]
        [InlineData(false)]
        public void Held_WAL_is_reported_once_per_doubling_with_file_sizes_age_and_process(bool on)
        {
            using var fixture = new SharedOneFileTruncateFixture();
            using var listener = new Listener(fixture.Filename);
            var engine = fixture.Open(on);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var readers = fixture.Open(on);
            // Freeze the back-off: only the first commit over the threshold waits, with a small WAL.
            var settings = (EngineSettings)typeof(SharedEngine)
                .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            var now = Stopwatch.Frequency;
            settings.CheckpointBackoff.Timestamp = () => now;
            const int pages = 4;
            var value = 0;
            void Commit(int count) { for (var i = 0; i < count; i++) db.GetCollection("docs").Update(SharedOneFileTruncateFixture.Row(1, ++value)); }
            long Wal() => new System.IO.FileInfo(fixture.Log).Length;

            db.CheckpointSize = 0;
            var reader = readers.Query("docs", new Query());
            reader.Read().Should().BeTrue();
            db.CheckpointSize = pages;
            Commit(12);
            listener.Count.Should().Be(0, "no waiting attempt ran with a WAL of four checkpoint sizes yet");
            Wal().Should().BeGreaterThan(4L * pages * Constants.PAGE_SIZE);

            fixture.Checkpoint(db).Should().Be("partial:lease");
            if (!on)
            {
                listener.Count.Should().Be(0, "switched off, the product does not report");
                reader.Dispose();
                return;
            }
            listener.Count.Should().Be(1);
            var first = listener.Last;
            first.Level.Should().Be(EventLevel.Warning);
            first.EventId.Should().Be(4, "the documented, stable id of WalHeldByReader on LiteDB.Shared (3 is DisposeCloseOverdue)");
            first.PayloadNames.Should().Equal("fileName", "walBytes", "checkpointBytes", "heldMilliseconds", "processId");
            ((string)first.Payload[0]).Should().Be(fixture.Filename);
            ((long)first.Payload[1]).Should().BeGreaterOrEqualTo(4L * pages * Constants.PAGE_SIZE);
            ((long)first.Payload[2]).Should().Be((long)pages * Constants.PAGE_SIZE);
            ((long)first.Payload[3]).Should().BeGreaterOrEqualTo(0);
            ((int)first.Payload[4]).Should().Be(Environment.ProcessId, "the lease is this process's");

            fixture.Checkpoint(db).Should().EndWith(":lease", "the same reader still holds the WAL, with or without new work");
            listener.Count.Should().Be(1, "neither doubled nor a minute later");

            var reported = (long)first.Payload[1];
            while (Wal() < 3 * reported) Commit(8);
            listener.Count.Should().Be(1, "commits inside the back-off do not wait and do not report");
            fixture.Checkpoint(db);
            listener.Count.Should().Be(2);
            ((long)listener.Last.Payload[1]).Should().BeGreaterOrEqualTo(2 * reported);
            ((long)listener.Last.Payload[3]).Should().BeGreaterOrEqualTo((long)first.Payload[3], "the same snapshot is older now");

            var seen = 1;
            while (reader.Read()) seen++;
            seen.Should().Be(160);
            reader.Dispose();
            fixture.Checkpoint(db).Should().Be("truncated");
            listener.Count.Should().Be(2, "a WAL that was emptied is not reported");
            SharedOneFileTruncateFixture.Verify(db, value);

            // A new reader, a new episode: reported at four checkpoint sizes again.
            using (var next = readers.Query("docs", new Query()))
            {
                next.Read().Should().BeTrue();
                Commit(12);
                fixture.Checkpoint(db).Should().Be("partial:lease");
                listener.Count.Should().Be(3);
                ((long)listener.Last.Payload[1]).Should().BeLessThan(reported * 2);
            }
        }

        [OneFileFact]
        public void Reader_after_the_WAL_was_emptied_is_a_new_episode_with_its_own_age()
        {
            // Versions start again at 0 after a truncation, so the first reader of each WAL
            // incarnation holds the same version number. The report must not take the second
            // reader for the first: neither its age nor the size reported for the first one.
            using var fixture = new SharedOneFileTruncateFixture();
            using var listener = new Listener(fixture.Filename);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            var readers = fixture.Open();
            const int pages = 4;
            var value = 0;
            void Commit(int count) { for (var i = 0; i < count; i++) db.GetCollection("docs").Update(SharedOneFileTruncateFixture.Row(1, ++value)); }
            long Wal() => fixture.LogLength;
            // Freeze the back-off: after each truncation only the first commit over the threshold
            // waits, with a WAL below four checkpoint sizes. On the wall clock a runner stall
            // lets a later commit wait and report the new episode early, and the explicit
            // checkpoint below then reports a genuine doubling of that smaller size.
            var settings = (EngineSettings)typeof(SharedEngine)
                .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            var now = Stopwatch.Frequency;
            settings.CheckpointBackoff.Timestamp = () => now;
            db.CheckpointSize = pages;

            fixture.Checkpoint(db).Should().Be("truncated");
            var first = readers.Query("docs", new Query());
            first.Read().Should().BeTrue();
            Commit(12);
            fixture.Checkpoint(db).Should().Be("partial:lease");
            listener.Count.Should().Be(1);
            var reported = (long)listener.Last.Payload[1];
            // The first episode ages before it ends.
            System.Threading.Thread.Sleep(400);
            while (first.Read()) { }
            first.Dispose();
            fixture.Checkpoint(db).Should().Be("truncated");

            var opened = Stopwatch.StartNew();
            var second = readers.Query("docs", new Query());
            second.Read().Should().BeTrue();
            while (Wal() < reported) Commit(2);
            Wal().Should().BeLessThan(2 * reported, "not doubled: only a new episode makes this report due");
            fixture.Checkpoint(db).Should().Be("partial:lease");
            listener.Count.Should().Be(2, "the first waiting attempt of a new WAL incarnation over four checkpoint sizes reports");
            ((long)listener.Last.Payload[3]).Should().BeLessOrEqualTo(opened.ElapsedMilliseconds,
                "the age is the second reader's, not the first one's");
            ((int)listener.Last.Payload[4]).Should().Be(Environment.ProcessId);
            while (second.Read()) { }
            second.Dispose();
            fixture.Checkpoint(db).Should().Be("truncated");
            SharedOneFileTruncateFixture.Verify(db, value);
        }

        [OneFileFact]
        public async Task Held_WAL_names_the_other_process_that_holds_the_snapshot()
        {
            using var fixture = new SharedOneFileTruncateFixture();
            using var listener = new Listener(fixture.Filename);
            var engine = fixture.Open();
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            var holder = await fixture.Child();
            (await SharedOneFileTruncateFixture.Ask(holder, "hold", "holding:")).Should().Be("0");
            db.CheckpointSize = 2;
            for (var i = 1; i <= 12; i++) db.GetCollection("docs").Update(SharedOneFileTruncateFixture.Row(1, i));
            fixture.Checkpoint(db).Should().Be("partial:lease");
            listener.Count.Should().BeGreaterThan(0);
            ((int)listener.Last.Payload[4]).Should().Be(holder.ProcessId);
            (await SharedOneFileTruncateFixture.Ask(holder, "release", "released:")).Should().Be("160");
            fixture.Checkpoint(db).Should().Be("truncated");
            SharedOneFileTruncateFixture.Verify(db, 12);
        }

        private sealed class Listener : EventListener
        {
            private readonly string _file;
            private readonly List<EventWrittenEventArgs> _events = new List<EventWrittenEventArgs>();

            internal Listener(string file) { _file = file; }

            internal int Count { get { lock (_events) return _events.Count; } }
            internal EventWrittenEventArgs Last { get { lock (_events) return _events[_events.Count - 1]; } }

            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "LiteDB.Shared") this.EnableEvents(source, EventLevel.Warning);
            }

            protected override void OnEventWritten(EventWrittenEventArgs data)
            {
                // Other tests of this process may hold a WAL too; _file is null while the base constructor runs.
                if (data.EventId != SharedDiagnostics.WalHeldByReaderId || _file == null || (string)data.Payload[0] != _file) return;
                lock (_events) _events.Add(data);
            }
        }
    }
}
#endif
