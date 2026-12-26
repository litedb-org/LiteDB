#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;

namespace LiteDB.Internals
{
    /// <summary>
    /// One-file Shared with truncation next to attached processes switched on: the test's own
    /// participant, which records what every checkpoint attempt did, and child participants
    /// driven line by line (<c>one-file-truncate</c> in the harness).
    /// </summary>
    internal sealed class SharedOneFileTruncateFixture : IDisposable
    {
        internal readonly SharedOneFilePublicationFixture Files;
        internal readonly string Password;
        internal readonly List<string> Outcomes = new List<string>();
        internal Action<string> Stage;
        /// <summary>Drain deadline of this process's waiting attempts; null is the product's.</summary>
        internal int? Drain;
        /// <summary>DurableCommits of this process's participants; false opts their commits out.</summary>
        internal bool DurableCommits = true;
        /// <summary>Long, so that what a checkpoint finds does not depend on the speed of the machine.</summary>
        internal TimeSpan PinIdleLimit = SharedOneFilePublicationFixture.LongIdle;
        private readonly List<IDisposable> _owned = new List<IDisposable>();

        internal SharedOneFileTruncateFixture(string password = null, bool legacy = false)
        {
            Password = password;
            Files = new SharedOneFilePublicationFixture(password, legacy);
        }

        internal string Filename => Files.Filename;
        internal string Log => Files.Log;
        /// <summary>Physical length of a log file that holds nothing: an encrypted one keeps its preamble.</summary>
        internal long EmptyLength => Password == null ? 0 : Constants.PAGE_SIZE;
        internal long LogLength => File.Exists(Log) ? new FileInfo(Log).Length : -1;

        /// <summary>
        /// Pages in an unencrypted log, as the engine counts them for its checkpoint thresholds. The file is
        /// longer: each page has a trailer, and the end is padded by less than a page.
        /// </summary>
        internal long LogPages => LogLength / WalChecksum.FrameSize;

        internal EngineSettings Settings(bool on = true)
        {
            var settings = Files.Settings;
            settings.SharedTruncateWithPeers = on;
            settings.CheckpointOutcome = outcome => { lock (Outcomes) Outcomes.Add(outcome); };
            settings.CheckpointStage = stage => Stage?.Invoke(stage);
            settings.CheckpointDrainMilliseconds = Drain;
            settings.DurableCommits = DurableCommits;
            return settings;
        }

        internal SharedEngine Open(bool on = true)
        {
            var engine = new SharedEngine(this.Settings(on)) { CoordinatedIdleLimit = TimeSpan.FromMinutes(1), PinIdleLimit = PinIdleLimit };
            _owned.Add(engine);
            return engine;
        }

        /// <summary>A checkpoint of this process and what its last attempt did.</summary>
        internal string Checkpoint(LiteDatabase db)
        {
            lock (Outcomes) Outcomes.Clear();
            db.Checkpoint();
            lock (Outcomes) return Outcomes.Count == 0 ? "none" : Outcomes[Outcomes.Count - 1];
        }

        internal async Task<MvccProcess> Child(string stage = null, bool on = true, int? drain = null)
        {
            var child = this.Start(stage, on, drain);
            await child.Expect("ready");
            return child;
        }

        /// <summary>A child that may not get as far as "ready" yet: one paused in, or blocked by, its attach.</summary>
        internal MvccProcess Start(string stage = null, bool on = true, int? drain = null)
        {
            var child = new MvccProcess("one-file-truncate", Filename, Password, stage ?? "-",
                testingHook: (on ? "on" : "off") + (drain.HasValue ? ":" + drain.Value : ""));
            _owned.Add(child);
            return child;
        }

        internal static async Task<string> Ask(MvccProcess child, string command, string prefix)
        {
            child.Send(command);
            var line = await child.ReadLine(TimeSpan.FromSeconds(20));
            line.Should().StartWith(prefix, "the child answers '" + command + "'");
            return line.Substring(prefix.Length);
        }

        /// <summary>Slots of the coordination file that hold a ready participant.</summary>
        internal static int Attached(SharedMemoryReaderTable table)
        {
            var authority = table.Authority;
            return Enumerable.Range(0, authority.Header.Processes).Count(slot =>
                authority.Map.Load(SharedMemoryLayout.Blocks + (long)slot * authority.Header.Stride) == 1 &&
                authority.Locks.IsLive(slot));
        }

        internal Mutex Bootstrap() => SharedMutexFactory.Create(
            SharedMutexNameFactory.CreateUsingSha1(SharedMemoryAuthority.PathFor(Filename)) + ".Bootstrap");

        internal static void Verify(LiteDatabase db, int first) => SharedOneFilePublicationFixture.Verify(db, first);
        internal static BsonDocument Row(int id, int value) => SharedOneFilePublicationFixture.Row(id, value);

        public void Dispose()
        {
            for (var i = _owned.Count - 1; i >= 0; i--)
            {
                try { _owned[i].Dispose(); }
                catch (Exception) { /* A failed test's teardown must still remove the files. */ }
            }
            Files.Dispose();
        }
    }
}
#endif
