using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Internals
{
    /// <summary>
    /// A failed sync, a reopen over what the operating system still has cached, more commits, and a power loss:
    /// every commit that was confirmed after a successful sync must be there.
    /// </summary>
    public class FailedSyncReopen_Tests
    {
        /// <summary>
        /// A file as Linux treats it after fsync reported EIO: the written pages count as clean, so they stay
        /// readable, and no later sync writes them unless they are written again.
        /// </summary>
        private sealed class Device : MemoryStream, IDurableStream
        {
            private readonly List<(long Position, int Count)> _dirty = new List<(long, int)>();
            private byte[] _durable = Array.Empty<byte>();
            // A file system does not show old bytes behind the point where the file was cut and grew again.
            private long _cut = long.MaxValue;
            internal Func<bool> Fail = () => false;
            /// <summary>The process is gone: nothing it still does reaches the file.</summary>
            internal bool Killed;
            internal Action Written = () => { };

            internal Action BeforeSync = () => { };

            public void FlushToDisk()
            {
                this.BeforeSync();
                if (Killed) throw new IOException("The process was killed.");
                var fail = this.Fail();
                var image = new byte[this.Length];
                Buffer.BlockCopy(_durable, 0, image, 0, (int)Math.Min(_cut, Math.Min(_durable.Length, image.Length)));
                _cut = long.MaxValue;
                if (!fail)
                {
                    foreach (var (position, count) in _dirty.Where(x => x.Position < image.Length))
                        Buffer.BlockCopy(this.GetBuffer(), (int)position, image, (int)position, (int)Math.Min(count, image.Length - position));
                }
                // Of a failed sync the new length can arrive without the bytes.
                _durable = image;
                _dirty.Clear();
                if (fail) throw new IOException("The device failed.");
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (Killed) throw new IOException("The process was killed.");
                this.Written();
                _dirty.Add((this.Position, count));
                base.Write(buffer, offset, count);
            }

#if NETCOREAPP
            public override void Write(ReadOnlySpan<byte> buffer) => this.Write(buffer.ToArray(), 0, buffer.Length);
#endif

            public override void SetLength(long value)
            {
                if (Killed) throw new IOException("The process was killed.");
                _cut = Math.Min(_cut, value);
                base.SetLength(value);
            }

            public override void WriteByte(byte value) => this.Write(new[] { value }, 0, 1);

            internal MemoryStream AfterPowerLoss()
            {
                var stream = new MemoryStream();
                stream.Write(_durable, 0, _durable.Length);
                stream.Position = 0;
                return stream;
            }
        }

        private static LiteDatabase Open(Stream data, Stream log, string password, int syncs) => new LiteDatabase(new LiteEngine(new EngineSettings
        {
            DataStream = data, LogStream = log, Password = password, CheckpointSyncs = syncs, CheckpointSyncsExperimental = syncs != 4
        }));

        [Theory]
        [InlineData(null, 4)]
        [InlineData("secret", 4)]
        [InlineData(null, 2)]
        [InlineData("secret", 2)]
        [InlineData(null, 1)]
        [InlineData("secret", 1)]
        public void Commits_after_a_failed_sync_and_a_reopen_survive_a_power_loss(string password, int syncs)
        {
            var problems = new List<string>();
            var failedAt = 1;
            for (var hit = true; hit; failedAt++)
            {
                hit = false;
                var count = 0;
                bool Fail() => ++count == failedAt;
                var data = new Device { Fail = Fail };
                var log = new Device { Fail = Fail };
                var confirmed = new List<int>();
                LiteDatabase db = null;

                void Do(Action action)
                {
                    try
                    {
                        db ??= Open(data, log, password, syncs);
                        action();
                    }
                    catch (Exception)
                    {
                        try { db?.Dispose(); } catch (Exception) { }
                        db = null;
                    }
                    if (count < failedAt) return;
                    hit = true;
                    try
                    {
                        using var after = Open(data.AfterPowerLoss(), log.AfterPowerLoss(), password, 4);
                        var found = after.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).ToList();
                        if (confirmed.Except(found).Any())
                            problems.Add($"sync {failedAt}: {string.Join(",", confirmed.Except(found))} of {confirmed.Count} missing");
                    }
                    catch (Exception ex) when (confirmed.Count > 0)
                    {
                        problems.Add($"sync {failedAt}: {confirmed.Count} confirmed, then {ex.GetType().Name}: {ex.Message}");
                    }
                    catch (LiteException) { } // nothing was confirmed yet
                }

                void Insert(int from, int to)
                {
                    for (var i = from; i <= to; i++)
                    {
                        var id = i;
                        Do(() =>
                        {
                            db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id, ["x"] = new string('x', 9000) });
                            confirmed.Add(id);
                        });
                    }
                }

                Insert(1, 3);
                Do(() => db.Checkpoint());
                Insert(4, 6);
                Do(() => { var open = db; db = null; open.Dispose(); });
                Insert(7, 9);
                try { db?.Dispose(); } catch (Exception) { }
                Assert.True(confirmed.Count >= 7, $"sync {failedAt}: only {confirmed.Count} commits");
            }
            Assert.True(failedAt > 12, "no failed sync was modeled");
            Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Distinct()));
        }

        /// <summary>
        /// A process was killed between the header of a new database and its sync. The next one gets the only report
        /// that the header was lost, at its open or at its first commit.
        /// </summary>
        [Theory]
        [InlineData(null, false)]
        [InlineData(null, true)]
        [InlineData("secret", false)]
        [InlineData("secret", true)]
        public void Header_that_a_killed_process_never_synced_is_not_lost(string password, bool fails)
        {
            var created = new MemoryStream();
            using (Open(created, new MemoryStream(), password, 4)) { }
            var bytes = created.ToArray();
            var data = new Device();
            var log = new Device();
            // The hidden page has a sync of its own.
            var hidden = password == null ? 0 : Constants.PAGE_SIZE;
            data.Write(bytes, 0, hidden);
            data.FlushToDisk();
            data.Write(bytes, hidden, bytes.Length - hidden);
            var failures = 0;
            data.Fail = () => fails && failures++ == 0;

            void Insert()
            {
                using var db = Open(data, log, password, 4);
                db.CheckpointSize = 0;
                db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                using var after = Open(data.AfterPowerLoss(), log.AfterPowerLoss(), password, 4);
                Assert.Equal(1, after.GetCollection("rows").Count());
            }

            if (fails) Assert.ThrowsAny<IOException>(Insert);
            Insert();
        }

        /// <summary>
        /// The same for every later sync of the data file, for example that of the header which a checkpoint publishes:
        /// the process is killed right before it, and the next open gets the report of the loss.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void Header_that_a_killed_checkpoint_never_synced_is_not_lost(string password)
        {
            var reports = 0;
            for (var kill = 1; ; kill++)
            {
                var data = new Device();
                var log = new Device();
                int syncs = 0, failures = 0;
                var killed = false;
                data.BeforeSync = () =>
                {
                    // Nothing after the kill reaches the device either.
                    if (killed || ++syncs == kill) { killed = true; throw new InvalidOperationException("killed"); }
                };
                log.BeforeSync = () => { if (killed) throw new InvalidOperationException("killed"); };
                var confirmed = new List<int>();

                void Work(int from, int to, bool checkpoint)
                {
                    using var db = Open(data, log, password, 4);
                    for (var id = from; id <= to; id++)
                    {
                        db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = id, ["x"] = new string('x', 9000) });
                        confirmed.Add(id);
                        if (checkpoint) db.Checkpoint();
                    }
                    if (checkpoint) return;
                    // Before the close, whose checkpoint would write the header again.
                    using var after = Open(data.AfterPowerLoss(), log.AfterPowerLoss(), password, 4);
                    Assert.Empty(confirmed.Except(after.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32)));
                }

                try { Work(1, 3, checkpoint: true); }
                catch (Exception) when (killed) { }
                if (!killed) break;
                data.BeforeSync = log.BeforeSync = () => { };
                killed = false;
                data.Fail = () => failures++ == 0;
                try { Work(10, 11, checkpoint: false); }
                catch (IOException) { reports++; }
                Work(20, 21, checkpoint: false);
            }
            Assert.True(reports > 5, $"only {reports} losses were reported");
        }

        /// <summary>
        /// The process is killed as soon as a data sync of a checkpoint failed, so it cannot write the header again.
        /// The next open reads the new header from the cache and removes its journal: it must write the header first.
        /// </summary>
        [Theory]
        [InlineData(null, 4)]
        [InlineData("secret", 4)]
        [InlineData(null, 2)]
        [InlineData("secret", 2)]
        public void Commits_survive_a_kill_right_after_a_failed_data_sync(string password, int syncs)
        {
            var hits = 0;
            for (var failedAt = 1; failedAt == hits + 1; failedAt++)
            {
                var data = new Device();
                var log = new Device();
                using (var db = Open(data, log, password, syncs)) db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 1 });
                var checkpointed = Open(data, log, password, syncs);
                checkpointed.CheckpointSize = 0;
                for (var i = 0; i < 9; i++) checkpointed.GetCollection("other_" + i).Insert(new BsonDocument { ["_id"] = 1 });
                checkpointed.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 2 });
                var count = 0;
                data.Fail = () => ++count == failedAt && (log.Killed = data.Killed = true);
                try { checkpointed.Checkpoint(); } catch (Exception) { }
                if (data.Killed) hits++;
                try { checkpointed.Dispose(); } catch (Exception) { }
                data.Fail = () => false;
                data.Killed = log.Killed = false;
                // The killed process can have left the journal in the cache only, and it protects the header.
                var journalSynced = false;
                var early = false;
                log.Fail = () => { journalSynced = true; return false; };
                data.Written = () => early |= !journalSynced;

                using (var db = Open(data, log, password, syncs))
                {
                    Assert.False(early, "the data file was written before the log was synced");
                    db.CheckpointSize = 0;
                    db.GetCollection("rows").Insert(new BsonDocument { ["_id"] = 3 });
                    using var after = Open(data.AfterPowerLoss(), log.AfterPowerLoss(), password, 4);
                    Assert.Equal(new[] { 1, 2, 3 }, after.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32));
                    Assert.Equal(10, after.GetCollectionNames().Count());
                }
            }
            Assert.True(hits > 0, "no failed sync was modeled");
        }
    }
}
