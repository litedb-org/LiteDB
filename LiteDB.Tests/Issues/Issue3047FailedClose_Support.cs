using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB.Tests.Issues
{
    // The failures, the database and the event listener of these tests.
    public partial class Issue3047FailedClose_Tests
    {
        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["text"] = new string((char)('a' + id), 6000) };

        /// <summary>This kind of connection asks for one-file Shared, which this platform refuses.</summary>
        private static bool NeedsOneFile(string kind) =>
#if NET8_0_OR_GREATER
            kind.StartsWith("shared") && !kind.Contains("legacy") && !LiteDB.Client.Shared.SharedMemoryAuthority.IsPlatformQualified;
#else
            false;
#endif

        private static IDisposable Fail(LiteEngine engine, Database file, string failure, Action hit)
        {
            var checkpointing = false;
            if (failure == "data-write")
            {
                engine.SimulateDataWriteFail = page => { hit(); throw new IOException(Failure); };
                return null;
            }
            engine.CheckpointStage = stage =>
            {
                checkpointing = true;
                if (stage != failure) return;
                hit();
                throw new IOException(Failure);
            };
            if (!failure.EndsWith("sync")) return null;
            var target = failure == "data-sync" ? file.Filename : file.Log;
            return new SyncErrno(path =>
            {
                if (!checkpointing || path != target) return 0;
                hit();
                return EIO;
            });
        }

        /// <summary>
        /// For a listener: ends the injected failure, and opens the database on another thread. So no lock of the close
        /// is in the way, also not one that the calling thread could take twice.
        /// </summary>
        private static bool OpensOnAnotherThread(Database file, string kind)
        {
            NativeFileSync.SimulateErrno = null;
            var count = 0;
            var other = new Thread(() =>
            {
                try { using var db = file.Open(kind); count = db.GetCollection("rows").Count(); }
                catch (Exception) { /* Stays at 0. */ }
            }) { IsBackground = true };
            other.Start();
            return other.Join(TimeSpan.FromSeconds(20)) && count > 0;
        }

        private sealed class Database : IDisposable
        {
            private readonly TempFile _file = new TempFile();
            private readonly string _password;

            /// <summary>One checkpointed row. Later inserts stay in the log until a close.</summary>
            internal Database(string password)
            {
                _password = password;
                using var db = new LiteDatabase(new LiteEngine(this.Settings()));
                db.GetCollection("rows").Insert(Row(0));
            }

            internal string Filename => _file.Filename;

            internal string Log => FileHelper.GetLogFile(_file.Filename);

            internal EngineSettings Settings() => new EngineSettings { Filename = this.Filename, Password = _password };

            internal LiteDatabase Open(string kind) => kind == "direct"
                ? new LiteDatabase(new LiteEngine(this.Settings())) : this.OpenShared(0, kind == "shared");

            internal LiteDatabase OpenShared(int linger, bool oneFile) => new LiteDatabase(new ConnectionString
            {
                Filename = this.Filename, Password = _password, Connection = ConnectionType.Shared,
                SharedLinger = linger, SharedOneFile = oneFile
            });

            /// <summary>Every row once: recovered from the log, and then from the data file alone.</summary>
            internal void VerifyRows(params int[] ids)
            {
                using (var db = new LiteDatabase(new LiteEngine(this.Settings())))
                {
                    Verify(db, ids);
                    db.Checkpoint();
                }
                File.Exists(this.Log).Should().BeFalse("the later close completed");
                this.VerifyDataFileAlone(ids);
            }

            /// <summary>These rows are there, whatever became of a write whose caller got an error.</summary>
            internal void VerifyAtLeast(params int[] ids)
            {
                using var db = new LiteDatabase(new LiteEngine(this.Settings()));
                db.GetCollection("rows").FindAll().Select(row => row["_id"].AsInt32).Should().Contain(ids);
            }

            internal void VerifyDataFileAlone(params int[] ids)
            {
                using var copy = new TempFile();
                File.Copy(this.Filename, copy.Filename, overwrite: true);
                using var db = new LiteDatabase(new ConnectionString { Filename = copy.Filename, Password = _password });
                Verify(db, ids);
            }

            private static void Verify(LiteDatabase db, int[] ids) =>
                db.GetCollection("rows").Query().OrderBy("_id").ToArray().Select(row => JsonSerializer.Serialize(row))
                    .Should().Equal(ids.Select(id => JsonSerializer.Serialize(Row(id))));

            public void Dispose()
            {
                if (File.Exists(this.Log)) File.Delete(this.Log);
                _file.Dispose();
            }
        }

        private sealed class SyncErrno : IDisposable
        {
            internal SyncErrno(Func<string, int> errno) => NativeFileSync.SimulateErrno = errno;

            public void Dispose() => NativeFileSync.SimulateErrno = null;
        }

        internal sealed class Report
        {
            internal int Id;
            internal string Type, Message, Log;
        }

        /// <summary>Every report of a failed checkpoint or close of one file.</summary>
        internal sealed class CloseEvents : EventListener
        {
            private readonly string _filename;
            private readonly List<Report> _reports = new List<Report>();
            internal Action Raised;

            internal CloseEvents(string filename) => _filename = filename;

            internal Report[] All { get { lock (_reports) return _reports.ToArray(); } }

            protected override void OnEventSourceCreated(EventSource source)
            {
                if (source.Name == "LiteDB.Shared") this.EnableEvents(source, EventLevel.Warning);
            }

            protected override void OnEventWritten(EventWrittenEventArgs e)
            {
                if (e.EventId != 1 && e.EventId != 6 && e.EventId != 7) return;
                if (e.Payload?[0] as string != _filename) return;
                lock (_reports)
                    _reports.Add(new Report
                    {
                        Id = e.EventId, Type = (string)e.Payload[1], Message = (string)e.Payload[2],
                        Log = e.EventId == 7 ? (string)e.Payload[3] : null
                    });
                this.Raised?.Invoke();
            }
        }
    }
}
