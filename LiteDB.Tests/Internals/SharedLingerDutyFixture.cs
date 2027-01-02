#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;

namespace LiteDB.Internals
{
    /// <summary>
    /// Shared linger slice S2 (design v2.1 sections 3.2 and 3.5): what the last Dispose of a
    /// process leaves on disk. Second processes are real children driven by named steps.
    /// </summary>
    public abstract class SharedLingerDutyFixture : IDisposable
    {
        protected readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-duty-" + Guid.NewGuid().ToString("N"));
        private readonly string _copies = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-copy-" + Guid.NewGuid().ToString("N"));
        private readonly List<IDisposable> _owned = new List<IDisposable>();
        protected string Filename => Path.Combine(_directory, "test.db");
        protected string Log => FileHelper.GetLogFile(Filename);

        protected SharedLingerDutyFixture()
        {
            Directory.CreateDirectory(_directory);
            Directory.CreateDirectory(_copies);
        }

        protected const int Lingering = 60000;

        protected ConnectionString Connection(int linger, bool readOnly = false, string password = null) => new ConnectionString
        {
            Filename = Filename, Connection = ConnectionType.Shared, SharedOneFile = true,
            SharedLinger = linger, ReadOnly = readOnly, Password = password
        };

        protected static SharedEngine Engine(LiteDatabase db) => LiteDB.Tests.DatabaseEngine.Shared(db);

        protected static BsonDocument Row(int id, string value = "saved") => new BsonDocument { ["_id"] = id, ["value"] = value };

        protected static string[] Docs(LiteDatabase db) => db.GetCollection("docs").FindAll()
            .Select(doc => doc["_id"].AsInt32 + "=" + doc["value"].AsString).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        /// <summary>The WAL is absent or has length zero.</summary>
        protected bool LogEmpty => !File.Exists(Log) || new FileInfo(Log).Length == 0;

        /// <summary>
        /// The contract of Dispose: the data file alone is the whole database. Copies only the
        /// data file to another directory and reads the copy cold, without any WAL.
        /// </summary>
        protected string[] DataFileAlone(string password = null)
        {
            var copy = Path.Combine(_copies, Guid.NewGuid().ToString("N") + ".db");
            File.WriteAllBytes(copy, TempFile.ReadAllBytesShared(Filename));
            using var db = new LiteDatabase(new ConnectionString { Filename = copy, Password = password, ReadOnly = true });
            return Docs(db);
        }

        /// <summary>Stages the idle checkpoint reported while <paramref name="action"/> ran.</summary>
        protected static List<string> IdleStages(Action action, Action<string> at = null)
        {
            var stages = new List<string>();
            SharedEngine.IdleCheckpointStage = stage => { lock (stages) stages.Add(stage); at?.Invoke(stage); };
            try { action(); }
            finally { SharedEngine.IdleCheckpointStage = null; }
            return stages;
        }

        /// <summary>
        /// Idle stages of <paramref name="action"/> while this database's main mutex is held elsewhere until
        /// the idle step's tenure reacquisition times out ("reacquire-timeout"); then main is free again for
        /// the close that follows. The real path of a writable leaver whose step could not get main.
        /// </summary>
        protected List<string> IdleStagesWithReacquireRefused(Action action)
        {
            using var hold = new SharedLingerMainHold(Filename);
            return IdleStages(action, stage => { if (stage == "reacquire-timeout") hold.Release(); });
        }

        /// <summary>Stages every post-detach sweep reported while <paramref name="action"/> ran.</summary>
        protected static List<string> SweepStages(Action action, Action<string> at = null)
        {
            var stages = new List<string>();
            SharedLogSweep.SweepStage = stage => { lock (stages) stages.Add(stage); at?.Invoke(stage); };
            try { action(); }
            finally { SharedLogSweep.SweepStage = null; }
            return stages;
        }

        private protected Peer StartPeer(int linger, string password = null, bool durable = true)
        {
            var peer = new Peer(Filename, linger, password, durable);
            _owned.Add(peer);
            return peer;
        }

        private protected Events Listen()
        {
            var events = new Events();
            _owned.Add(events);
            return events;
        }

        /// <summary>Events of the LiteDB.Shared source for this fixture's database.</summary>
        private protected sealed class Events : EventListener
        {
            private readonly List<EventWrittenEventArgs> _events = new List<EventWrittenEventArgs>();

            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "LiteDB.Shared") this.EnableEvents(source, EventLevel.Verbose);
            }

            protected override void OnEventWritten(EventWrittenEventArgs data)
            {
                lock (_events) _events.Add(data);
            }

            /// <summary>(event name, exception type, message) of each IdleCheckpointFailed raised for <paramref name="filename"/>.</summary>
            internal (string Name, string Type, string Message)[] For(string filename)
            {
                lock (_events)
                    return _events.Where(data => data.EventId == 1 && (string)data.Payload[0] == filename)
                        .SelectPlain(data => (data.EventName, (string)data.Payload[1], (string)data.Payload[2])).ToArray();
            }

            /// <summary>The reason of each IdleCheckpointSkipped raised for <paramref name="filename"/>, checked for id, name and level.</summary>
            internal string[] Skips(string filename)
            {
                lock (_events)
                {
                    var skipped = _events.Where(data => data.EventId == 2 && (string)data.Payload[0] == filename).ToArray();
                    skipped.All(data => data.EventName == "IdleCheckpointSkipped" && data.Level == EventLevel.Informational && data.Payload.Count == 2)
                        .Should().BeTrue("event 2 is IdleCheckpointSkipped(fileName, reason) at Informational");
                    return skipped.Select(data => (string)data.Payload[1]).ToArray();
                }
            }

            /// <summary>The number of DisposeCloseOverdue (event 3, a warning) raised for <paramref name="filename"/>.</summary>
            internal int Overdue(string filename)
            {
                lock (_events)
                    return _events.Count(data => data.EventId == 3 && data.Level == EventLevel.Warning && (string)data.Payload[0] == filename);
            }

            /// <summary>Every event of the source is one of the two, and failures are warnings.</summary>
            internal void OnlyKnownEvents()
            {
                lock (_events)
                    _events.All(data => data.EventId == 2 || (data.EventId == 1 && data.Level == EventLevel.Warning)).Should().BeTrue();
            }
        }

        /// <summary>
        /// A second process (harness mode one-file-linger-peer). Each command has one named
        /// reply; only that reply is progress. A missing or different reply fails with the
        /// last step the child completed, so a stall is never mistaken for a slow machine.
        /// </summary>
        private protected sealed class Peer : IDisposable
        {
            private static readonly TimeSpan StallWindow = TimeSpan.FromSeconds(15);
            private readonly MvccProcess _process;
            private readonly Stopwatch _clock = Stopwatch.StartNew();
            private string _last = "none";
            private TimeSpan _completedAt;

            internal Peer(string filename, int linger, string password, bool durable = true)
            {
                _process = new MvccProcess("one-file-linger-peer", filename, password, linger.ToString(), testingHook: durable ? null : "nd");
                this.Reply("ready");
            }

            /// <summary>Send a command and return its reply; <paramref name="expected"/> defaults to the echo.</summary>
            internal string Do(string command, string expected = null)
            {
                _process.Send(command);
                return this.Reply(expected ?? Echo(command));
            }

            /// <summary>Send without waiting: the reply comes from a stage the command is held at.</summary>
            internal void Send(string command) => _process.Send(command);

            /// <summary>The next line must be <paramref name="expected"/>, or start with it when it ends in a colon.</summary>
            internal string Reply(string expected)
            {
                string line;
                try { line = _process.ReadLine(StallWindow).GetAwaiter().GetResult(); }
                catch (Exception error) { throw this.Stalled(expected, null, error); }
                var matches = expected.EndsWith(":", StringComparison.Ordinal) ? line.StartsWith(expected, StringComparison.Ordinal) : line == expected;
                if (!matches) throw this.Stalled(expected, line, null);
                _last = line;
                _completedAt = _clock.Elapsed;
                return line;
            }

            private static string Echo(string command) => command switch
            {
                "open" => "opened",
                "open:ro" => "opened",
                "begin" => "begun",
                "rollback" => "rolled-back",
                "close" => "closed:",
                "release" => "released",
                "read" => "read:",
                "seen" => "seen:",
                "engine" => "engine:",
                _ when command.StartsWith("hold:", StringComparison.Ordinal) => "holding",
                _ => command
            };

            /// <summary>The stages of one kind ("idle", "sweep", "final", "crash") the child reached so far.</summary>
            internal string[] Seen(string kind) => this.Do("seen").Substring(5).Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Where(stage => stage.StartsWith(kind + ":", StringComparison.Ordinal)).Select(stage => stage.Substring(kind.Length + 1)).ToArray();

            internal void Exit()
            {
                _process.Send("exit");
                this.Reply("done");
                _process.Finish().GetAwaiter().GetResult();
            }

            /// <summary>Kill the child. <paramref name="othersAttached"/>: another process still has the files open.</summary>
            internal void Kill(bool othersAttached = false) => _process.Kill(sharedFilesRemainOpen: othersAttached).GetAwaiter().GetResult();

            private InvalidOperationException Stalled(string expected, string received, Exception error) => new InvalidOperationException(
                $"Peer process: expected '{expected}', received '{received ?? "<nothing>"}'. Last completed step '{_last}' at {_completedAt}; " +
                $"now {_clock.Elapsed}; stall window {StallWindow}.", error);

            public void Dispose() => _process.Dispose();
        }

        public virtual void Dispose()
        {
            SharedEngine.IdleCheckpointStage = null;
            SharedLogSweep.SweepStage = null;
            SharedIdleStamp.IdleStampStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            SharedMutexPin.TenureReleaseStage = null;
            EngineState.SimulateProcessCrash = null;
            foreach (var owned in _owned)
            {
                try { owned.Dispose(); }
                catch (Exception) { /* A failed test may have left a child behind; cleanup goes on. */ }
            }
            LiteDatabase.ReleaseAllIdle();
            WindowsFileRelease.DeleteDirectory(_directory);
            WindowsFileRelease.DeleteDirectory(_copies);
        }
    }
}
#endif
