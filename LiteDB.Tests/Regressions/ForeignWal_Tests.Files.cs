using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Engine;
using Xunit;
using static LiteDB.Constants;

namespace LiteDB.Tests.Regressions
{
    public partial class ForeignWal_Tests
    {
        private static byte[] Damage(byte[] wal, string password, int frame)
        {
            var damaged = (byte[])wal.Clone();
            damaged[Preamble(password) + frame * WalChecksum.FrameSize + 400] ^= 1;
            return damaged;
        }

        private static int Preamble(string password) => password == null ? 0 : PAGE_SIZE;

        // The data file is published (it is what the checkpoint leaves), the old frames are still there.
        private static bool Obsolete((byte[] Data, byte[] Wal) image, string password, byte[] final) =>
            image.Wal.Length > Preamble(password) && image.Data.SequenceEqual(final);

        private static List<(byte[] Data, byte[] Wal)> CheckpointImages(string password, int syncs, out byte[] final) =>
            CheckpointImages(password, syncs, out final, out _);

        private static List<(byte[] Data, byte[] Wal)> CheckpointImages(string password, int syncs, out byte[] final, out byte[] old)
        {
            using var data = new RecordingStream();
            using var log = new RecordingStream();
            using var engine = new LiteEngine(Settings(data, log, password, syncs));
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            old = data.ToArray();
            // The log to record belongs to the next generation.
            Write(db, 0);
            db.Checkpoint();
            for (var value = 1; value <= 5; value++) Write(db, value);
            var images = Record(data, log, () => db.Checkpoint());
            final = data.ToArray();
            return images;
        }

        private static List<(byte[] Data, byte[] Wal)> OpenImages((byte[] Data, byte[] Wal) image, string password, int syncs)
        {
            using var data = new RecordingStream(image.Data);
            using var log = new RecordingStream(image.Wal);
            return Record(data, log, () => new LiteEngine(Settings(data, log, password, syncs)).Dispose());
        }

        private static EngineSettings Settings(Stream data, Stream log, string password, int syncs) => new EngineSettings
        {
            DataStream = data, LogStream = log, Password = password, CheckpointSyncs = syncs, CheckpointSyncsExperimental = syncs != 4
        };

        private static List<(byte[] Data, byte[] Wal)> Record(RecordingStream data, RecordingStream log, Action action)
        {
            var images = new List<(byte[], byte[])> { (data.ToArray(), log.ToArray()) };
            data.Changed = log.Changed = () => images.Add((data.ToArray(), log.ToArray()));
            action();
            data.Changed = log.Changed = null;
            return images;
        }

        private static void Write(LiteDatabase db, int value) => db.GetCollection("docs").Upsert(
            Enumerable.Range(1, Documents).Select(id => new BsonDocument
                { ["_id"] = id, ["value"] = value, ["payload"] = new string('x', 700) }));

        /// <summary>A database whose documents have value 0 in the data file and the given value in the log.</summary>
        private static (byte[] Data, byte[] Wal) Crash(string password, int value, bool checkpoint = false)
        {
            using var files = new Pair(password);
            using var db = files.Database("direct");
            db.CheckpointSize = 0;
            Write(db, 0);
            db.Checkpoint();
            Write(db, value);
            if (checkpoint) db.Checkpoint();
            return (Pair.Read(files.Filename), Pair.Read(files.LogName));
        }

        private static (byte[] OldData, byte[] NewData, byte[] NewWal) Generations(string password)
        {
            using var files = new Pair(password);
            using var db = files.Database("direct");
            db.CheckpointSize = 0;
            Write(db, 1);
            db.Checkpoint();
            var old = Pair.Read(files.Filename);
            Write(db, 2);
            db.Checkpoint();
            Write(db, 3);
            return (old, Pair.Read(files.Filename), Pair.Read(files.LogName));
        }

        private sealed class RecordingStream : MemoryStream
        {
            internal Action Changed;
            /// <summary>Whether the next write fails, after a part of it.</summary>
            internal Func<bool> Failing;
            internal RecordingStream() { }
            internal RecordingStream(byte[] content) { this.Write(content, 0, content.Length); this.Position = 0; }
            public override void Write(byte[] buffer, int offset, int count) { this.Fail(buffer, offset, count); base.Write(buffer, offset, count); Changed?.Invoke(); }
            private void Fail(byte[] buffer, int offset, int count)
            {
                if (Failing?.Invoke() != true) return;
                base.Write(buffer, offset, count / 2 / 16 * 16);
                throw new IOException("No space left on device");
            }
            public override void SetLength(long value)
            {
                if (Failing != null && value != this.Length && Failing()) throw new IOException("No space left on device");
                var changed = value != this.Length;
                base.SetLength(value);
                if (changed) Changed?.Invoke();
            }
        }

        private sealed class Pair : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly string _password;
            private byte[] _data, _wal;
            internal Pair(string password) => _password = password;
            internal string Filename => _file.Filename;
            internal string LogName => FileHelper.GetLogFile(Filename);

            internal void Install(byte[] data, byte[] wal)
            {
                // A one-file Shared engine keeps its files for a second after Dispose. Windows Server 2022 deletes no mapped file.
                WindowsFileRelease.ReleaseIdleInDirectory(Path.GetDirectoryName(Filename));
                foreach (var file in Directory.GetFiles(Path.GetDirectoryName(Filename))) File.Delete(file);
                if (data != null) File.WriteAllBytes(Filename, data);
                if (wal.Length != 0) File.WriteAllBytes(LogName, wal);
                _data = data;
                _wal = wal;
            }

            internal LiteDatabase Database(string connection) => new LiteDatabase(new ConnectionString
            {
                Filename = Filename, Password = _password, ReadOnly = connection == "read-only",
                Connection = connection.StartsWith("shared") ? ConnectionType.Shared : ConnectionType.Direct,
                SharedOneFile = connection == "shared-one-file"
            });

            internal Exception Open(string connection) => Xunit.Record.Exception(() =>
            {
                using var db = Database(connection);
                db.GetCollection("docs").Count();
            });

            internal int[] Values(string connection)
            {
                using var db = Database(connection);
                return db.GetCollection("docs").FindAll().Select(x => x["value"].AsInt32).ToArray();
            }

            internal void RefusesTwice(string connection, int errorCode = LiteException.INVALID_DATABASE)
            {
                for (var i = 0; i < 2; i++)
                {
                    this.Open(connection).Should().BeAssignableTo<LiteException>().Which.ErrorCode.Should().Be(errorCode);
                    // An empty data file is refused by a read-only open anyway. INVALID_DATABASE alone has many other reasons.
                    this.Open(connection).Message.Should().Match(x => x.StartsWith("Cannot open this database") ||
                        connection == "read-only" && x.EndsWith("is empty and cannot be initialized in read-only mode."));
                    this.AssertUnchanged();
                }
            }

            internal void AssertUnchanged()
            {
                // Admission may create the name of the data file to lock it; an empty file is refused like a missing one.
                if (_data == null) (File.Exists(Filename) ? new FileInfo(Filename).Length : 0).Should().Be(0, "no database is created over the log");
                else Read(Filename).Should().Equal(_data);
                if (_wal.Length == 0) File.Exists(LogName).Should().BeFalse();
                else Read(LogName).Should().Equal(_wal, "the log is the only copy of its commits");
            }

            internal void AssertNoExtraFiles(bool logAllowed = false) =>
                Directory.GetFiles(Path.GetDirectoryName(Filename)).Where(x => !logAllowed || x != LogName).Should().Equal(Filename);

            internal void AssertNoExtraFilesBut(params string[] others) =>
                Directory.GetFiles(Path.GetDirectoryName(Filename)).Should().BeSubsetOf(others.Concat(new[] { Filename }));

            internal static byte[] Read(string path)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var bytes = new byte[stream.Length];
                stream.ReadRequired(bytes, 0, bytes.Length);
                return bytes;
            }

            public void Dispose() => _file.Dispose();
        }
    }
}
