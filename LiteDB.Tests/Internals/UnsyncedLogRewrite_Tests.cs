#if DEBUG || TESTING
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Internals
{
    /// <summary>
    /// What a failed sync of the log writes again when a grouped sync and one by the log's writer run beside each
    /// other: everything that no sync covered for certain, and no frame that one did.
    /// </summary>
    public class UnsyncedLogRewrite_Tests : IDisposable
    {
        private readonly TempFile _file = new TempFile();
        private readonly LiteEngine _engine;
        private readonly DiskService _disk;
        private readonly HashSet<long> _frames = new HashSet<long>();
        private long _rest = long.MaxValue;

        public UnsyncedLogRewrite_Tests()
        {
            _engine = new LiteEngine(new EngineSettings { Filename = _file.Filename });
            _engine.Pragma(Pragmas.CHECKPOINT, 0);
            _disk = Issues.Issue2821SavedCommit_Tests.Disk(_engine);
            _disk.LogRewritten = (position, all) =>
            {
                if (all) _rest = Math.Min(_rest, position);
                else _frames.Add(position);
            };
            this.Commit(1);
            this.Locked(() => _disk.LogSynced());
        }

        public void Dispose()
        {
            _engine.Dispose();
            _file.Dispose();
        }

        [Fact]
        public void A_sync_of_the_writer_beside_a_failed_group_sync_confirms_nothing()
        {
            var first = this.End;
            this.Locked(() => { _disk.SlotWritten(0); this.GroupSyncBegins(); });
            this.Locked(() => { _disk.SlotWritten(PAGE_SIZE); _disk.LogSynced(); });
            this.GroupSyncFails();
            _frames.Should().Equal(0, PAGE_SIZE);
            _rest.Should().Be(first);
        }

        [Fact]
        public void A_sync_of_the_writer_beside_a_group_sync_that_succeeds_is_confirmed_by_its_end()
        {
            this.Locked(() => { _disk.SlotWritten(0); this.GroupSyncBegins(); });
            this.Locked(() => { _disk.SlotWritten(PAGE_SIZE); _disk.LogSynced(); });
            this.Locked(() => _disk.GroupSyncEnded(synced: true));
            this.FailedSync();
            _frames.Should().BeEmpty();
            _rest.Should().Be(this.End);
        }

        [Fact]
        public void A_slot_written_during_a_group_sync_is_not_confirmed_by_it()
        {
            var first = this.End;
            this.Untracked(2); // frames that only the group's sync confirms
            this.Locked(_disk.GroupSyncStarts);
            this.Locked(() => _disk.SlotWritten(first));
            this.Locked(() => _disk.GroupSyncEnded(synced: true));
            this.FailedSync();
            _frames.Should().Equal(first);
            _rest.Should().Be(this.End);
        }

        [Fact]
        public void A_failed_sync_of_the_writer_writes_the_slots_of_a_running_group_sync_too()
        {
            this.Locked(() => { _disk.SlotWritten(0); _disk.GroupSyncStarts(); });
            this.Locked(() => _disk.RewriteUnsyncedLog());
            _frames.Should().Equal(0);
        }

        [Fact]
        public void A_cut_of_the_log_during_a_group_sync_keeps_its_slots()
        {
            var end = this.End;
            this.Locked(() => { _disk.SlotWritten(0); _disk.GroupSyncStarts(); });
            this.Locked(() => _disk.LogCut(end));
            this.GroupSyncFails();
            _frames.Should().Equal(0);
        }

        [Fact]
        public void What_follows_a_cut_of_the_log_is_not_confirmed_by_the_running_group_sync()
        {
            var first = this.End;
            this.Untracked(2);
            this.Locked(_disk.GroupSyncStarts);
            this.Locked(() => _disk.LogCut(first));
            this.Locked(() => _disk.GroupSyncEnded(synced: true));
            this.FailedSync();
            _rest.Should().Be(first);
        }

        [Fact]
        public void A_group_sync_that_has_not_begun_takes_nothing_from_a_sync_of_the_writer()
        {
            this.Locked(() => { _disk.SlotWritten(0); _disk.GroupSyncStarts(); });
            this.Locked(() => _disk.LogSynced());
            this.FailedSync();
            _frames.Should().BeEmpty();
            _rest.Should().Be(this.End);
        }

        [Fact]
        public void A_group_sync_that_never_ran_confirms_nothing()
        {
            this.Locked(() => { _disk.SlotWritten(0); _disk.GroupSyncStarts(); });
            this.Locked(_disk.GroupSyncStarts);
            this.Locked(() => _disk.GroupSyncEnded(synced: true));
            this.FailedSync();
            _frames.Should().BeEmpty("the next one covered it");
            this.Locked(() => { _disk.SlotWritten(PAGE_SIZE); _disk.GroupSyncStarts(); });
            this.Locked(_disk.GroupSyncStarts);
            this.FailedSync();
            _frames.Should().Equal(PAGE_SIZE);
            this.Locked(() => _disk.LogSynced());
            _frames.Clear();
            this.Locked(() => { _disk.SlotWritten(0); _disk.GroupSyncStarts(); _disk.GroupSyncEnded(synced: false); });
            _frames.Should().BeEmpty("no sync failed");
            this.FailedSync();
            _frames.Should().Equal(0);
        }

        [Fact]
        public void A_sync_of_the_writer_stands_alone_unless_a_group_sync_runs()
        {
            var alone = false;
            this.Locked(() => { this.GroupSyncBegins(); alone = _disk.LogSynced(); });
            alone.Should().BeFalse();
            this.Set("_groupSyncStoodAlone", true); // its thread waits for the writer lock
            this.Locked(() => alone = _disk.LogSynced());
            alone.Should().BeTrue();
            this.Locked(() => { this.GroupSyncBegins(); _disk.GroupSyncEnded(synced: true); alone = _disk.LogSynced(); });
            alone.Should().BeTrue();
        }

        [Fact]
        public void No_sync_is_tried_as_a_proof_after_one_failed()
        {
            this.Set("_logSyncProven", false);
            this.Set("_logSyncFailure", new System.IO.IOException("lost"));
            var prove = typeof(DiskService).GetMethod("ProveLogSync", BindingFlags.Instance | BindingFlags.NonPublic);
            Action sync = () => this.Locked(() => prove.Invoke(_disk, null));
            sync.Should().Throw<TargetInvocationException>().WithInnerException<System.IO.IOException>();
            typeof(DiskService).GetField("_logSyncProven", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_disk).Should().Be(false);
        }

        [Fact]
        public void Storage_that_cannot_sync_confirms_nothing()
        {
            this.Locked(() => { _disk.SlotWritten(0); _disk.GroupSyncStarts(); });
            this.Set("_logFlushDegraded", true);
            this.Locked(() => _disk.GroupSyncEnded(synced: true));
            this.FailedSync();
            _frames.Should().Equal(0);
        }

        private long End => _disk.GetFileLength(FileOrigin.Log);

        private void FailedSync() => this.Locked(() => { _rest = long.MaxValue; _disk.RewriteUnsyncedLog(); });

        private void GroupSyncBegins()
        {
            _disk.GroupSyncStarts();
            this.Set("_groupSyncBegan", true);
        }

        private void GroupSyncFails()
        {
            this.Set("_logSyncFailure", new System.IO.IOException());
            this.Locked(() => _disk.GroupSyncEnded(synced: false));
        }

        private void Set(string field, object value) =>
            typeof(DiskService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(_disk, value);

        private void Locked(Action action)
        {
            lock (_disk.WalWriterLock) action();
        }

        private void Commit(int id) =>
            _engine.Insert("rows", new[] { new BsonDocument { ["_id"] = id, ["text"] = new string('x', 6000) } }, BsonAutoId.ObjectId);

        /// <summary>Append a commit, and take back that its own sync confirmed it.</summary>
        private void Untracked(int id)
        {
            var end = this.End;
            this.Commit(id);
            this.Locked(() => _disk.LogCut(end));
        }
    }
}
#endif
