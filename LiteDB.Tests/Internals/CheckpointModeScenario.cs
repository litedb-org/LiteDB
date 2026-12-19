using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using FluentAssertions;
using LiteDB.Engine;

namespace LiteDB.Internals
{
    /// <summary>
    /// A database with a previous chain worth protecting: a header-only commit (user version 1) is the
    /// first WAL transaction, later commits rewrite the same pages, and the header moves on to user
    /// version 2. Replaying only a prefix of that chain would roll pages back (docs/checkpoint-modes.md).
    /// </summary>
    internal sealed class CheckpointModeScenario : IDisposable
    {
        internal const int Collections = 4;
        internal readonly List<CheckpointModeDevice.Event> Events = new List<CheckpointModeDevice.Event>();
        internal readonly CheckpointModeDevice Data, Log;
        internal readonly string Password;
        internal readonly int Mode;
        internal byte[] DataStart, LogStart;
        internal LiteEngine Engine;
        internal LiteDatabase Db;

        internal CheckpointModeScenario(int mode, string password, bool durableCommits = true)
        {
            Mode = mode;
            Password = password;
            Data = new CheckpointModeDevice(Events);
            Log = new CheckpointModeDevice(Events);
            Engine = new LiteEngine(Settings(Data, Log, password, mode, durableCommits));
            Db = new LiteDatabase(Engine, disposeOnClose: false) { CheckpointSize = 0 };
            for (var i = 0; i < Collections; i++) Db.GetCollection("c" + i).Insert(Doc(0, 0));
            Db.GetCollection("c0").EnsureIndex("value");
            Db.Checkpoint();
            // The chain being checkpointed: header-only commit first, then rewrites of the same pages.
            Db.UserVersion = 1;
            for (var i = 0; i < Collections; i++) Db.GetCollection("c" + i).Upsert(Docs(1));
            Db.GetCollection("c0").Update(Docs(2));
            Db.UserVersion = 2;
        }

        internal static EngineSettings Settings(Stream data, Stream log, string password, int mode,
            bool durableCommits = true, bool readOnly = false) => new EngineSettings
        {
            DataStream = data, LogStream = log, Password = password, CheckpointSyncs = mode,
            CheckpointSyncsExperimental = mode != 4,
            DurableCommits = durableCommits, ReadOnly = readOnly
        };

        internal static BsonDocument Doc(int id, int value) => new BsonDocument
        {
            ["_id"] = id, ["value"] = value, ["payload"] = new string((char)('a' + value), 900)
        };

        internal static BsonDocument[] Docs(int value) => Enumerable.Range(1, 6).Select(id => Doc(id, value)).ToArray();

        /// <summary>Start recording; the durable images now are the crash baseline.</summary>
        internal void Record()
        {
            DataStart = Data.Durable;
            LogStart = Log.Durable;
            Data.Recording = Log.Recording = true;
        }

        internal void Stop() => Data.Recording = Log.Recording = false;

        /// <summary>Every distinct durable (data, log) pair for power failing at each recorded event.</summary>
        internal IEnumerable<(string Label, byte[] Data, byte[] Log)> CrashImages(bool processCrashOnly = false)
        {
            var seen = new HashSet<string>();
            string[] variants = processCrashOnly ? new[] { "all" } : new[] { "none", "all", "last", "first-lost", "torn-last", "torn64-last" };
            for (var count = 0; count <= Events.Count; count++)
            {
                var dataVariants = variants.ToList();
                var nextIsDataSync = count < Events.Count && Events[count].Device == Data && Events[count].Synced != null;
                if (!processCrashOnly && nextIsDataSync)
                    for (var i = 0; i < CheckpointModeDevice.PendingWrites(Events, count, Data); i++) dataVariants.Add("only:" + i);
                foreach (var logVariant in variants)
                foreach (var dataVariant in dataVariants)
                {
                    var data = CheckpointModeDevice.Image(Events, count, Data, DataStart, dataVariant);
                    var log = CheckpointModeDevice.Image(Events, count, Log, LogStart, logVariant);
                    if (seen.Add(Hash(data) + Hash(log))) yield return ($"event {count}/{Events.Count} data={dataVariant} log={logVariant}", data, log);
                }
            }
        }

        private static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(bytes));
        }

        /// <summary>
        /// Independent oracle: every acknowledged commit, with no older page version. Read-only recovery
        /// leaves both files unchanged; a writable recovery keeps working in <paramref name="mode"/>.
        /// </summary>
        internal static void AssertRecovered(byte[] dataBytes, byte[] logBytes, string password, int mode, string label,
            int userVersion = 2, int c0Value = 2)
        {
            using var data = ChecksumTestFiles.Copy(dataBytes);
            using var log = ChecksumTestFiles.Copy(logBytes);
            using (var engine = new LiteEngine(Settings(data, log, password, mode, readOnly: true)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
                AssertContents(db, label + " read-only", userVersion, c0Value);
            data.ToArray().Should().Equal(dataBytes, label + ": read-only recovery changes no data byte");
            log.ToArray().Should().Equal(logBytes, label + ": read-only recovery changes no WAL byte");
            for (var round = 0; round < 2; round++)
            {
                using var engine = new LiteEngine(Settings(data, log, password, mode));
                using var db = new LiteDatabase(engine, disposeOnClose: false) { CheckpointSize = 0 };
                AssertContents(db, label + " writable " + round, userVersion, c0Value);
                db.GetCollection("after").Count().Should().Be(round, label);
                db.GetCollection("after").Insert(Doc(round + 1, 7));
                if (round == 0) db.Checkpoint();
            }
            using (var engine = new LiteEngine(Settings(data, log, password, 4, readOnly: true)))
            using (var db = new LiteDatabase(engine, disposeOnClose: false))
            {
                AssertContents(db, label + " reopened", userVersion, c0Value);
                db.GetCollection("after").Count().Should().Be(2, label);
            }
        }

        internal static void AssertContents(LiteDatabase db, string label, int userVersion, int c0Value)
        {
            db.UserVersion.Should().Be(userVersion, label);
            for (var i = 0; i < Collections; i++)
            {
                var value = i == 0 ? c0Value : 1;
                var expected = new[] { Doc(0, 0) }.Concat(Docs(value)).ToArray();
                db.GetCollection("c" + i).FindAll().OrderBy(d => d["_id"].AsInt32).Should().BeEquivalentTo(expected, label);
            }
            db.GetCollection("c0").Find(Query.EQ("value", c0Value)).Count().Should().Be(6, label + ": index");
        }

        public void Dispose()
        {
            Db?.Dispose();
            Engine?.Dispose();
            Data.Dispose();
            Log.Dispose();
        }
    }
}
