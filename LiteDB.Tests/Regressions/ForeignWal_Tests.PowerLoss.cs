using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;

namespace LiteDB.Tests.Regressions
{
    // A power loss keeps any part of what was written since the last sync.
    public partial class ForeignWal_Tests
    {
        private sealed class SyncedLog : MemoryStream, IDurableStream
        {
            internal byte[] Synced = new byte[0];
            internal Action Syncing;
            public void FlushToDisk()
            {
                Syncing?.Invoke();
                Synced = this.ToArray();
            }
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("wal-secret", false)]
        [InlineData(null, true)]
        public void Record_of_reclaimed_slots_never_outlives_a_commit_that_it_names(string password, bool reopened)
        {
            var data = new SyncedLog();
            var log = new SyncedLog();
            var images = new List<(byte[] Data, byte[] Wal)>();
            void LoseOneFrame()
            {
                var (now, synced) = (log.ToArray(), log.Synced);
                for (var at = Preamble(password); at + WalChecksum.FrameSize <= now.Length; at += WalChecksum.FrameSize)
                {
                    var frame = now.Skip(at).Take(WalChecksum.FrameSize);
                    if (frame.SequenceEqual(synced.Skip(at).Take(WalChecksum.FrameSize))) continue;
                    var image = (byte[])now.Clone();
                    // The device still has the old bytes, or none behind its old end.
                    Array.Clear(image, at, 4096);
                    if (at < synced.Length) Buffer.BlockCopy(synced, at, image, at, Math.Min(4096, synced.Length - at));
                    images.Add((data.ToArray(), image));
                }
            }
            // Commits that no sync covers until the checkpoint does.
            var settings = Settings(data, log, password, 4);
            settings.DurableCommits = false;
            using var engine = new LiteEngine(settings);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 1);
            db.Checkpoint();
            Write(db, 2);
            void Checkpoint(LiteDatabase database)
            {
                log.Syncing = LoseOneFrame;
                database.Checkpoint();
                log.Syncing = null;
            }
            BesideReader(db, () =>
            {
                // The first checkpoint beside a reader changes the file format, which syncs the log.
                Write(db, 3);
                Write(db, 4);
                db.Checkpoint();
                for (var value = 5; value <= 7; value++) Write(db, value);
                if (!reopened) Checkpoint(db);
            });
            if (reopened)
            {
                // The process was killed: another engine finds the commits and only checkpoints.
                var synced = log.Synced;
                var (left, leftLog) = (data.ToArray(), log.ToArray());
                data = new SyncedLog();
                data.Write(left, 0, left.Length);
                log = new SyncedLog { Synced = synced };
                log.Write(leftLog, 0, leftLog.Length);
                using var next = new LiteEngine(Settings(data, log, password, 4));
                using var nextDb = new LiteDatabase(next, disposeOnClose: false);
                nextDb.CheckpointSize = 0;
                BesideReader(nextDb, () => Checkpoint(nextDb));
            }
            images.Should().NotBeEmpty("the checkpoint syncs commits");
            using var files = new Pair(password);
            foreach (var image in images)
            {
                files.Install(image.Data, image.Wal);
                files.Values("direct").Distinct().Should().ContainSingle();
            }
        }
    }
}
