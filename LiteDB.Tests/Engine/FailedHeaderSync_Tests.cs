using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Tests.Utils;
using Xunit;

namespace LiteDB.Tests.Engine
{
    /// <summary>
    /// A checkpoint publishes the salt of the next log in the header and syncs the data file. When that sync fails, the
    /// system may drop the changed bytes from its list of what to write: they are read back, a later sync succeeds, and
    /// the device never gets them. A log written under that salt would then be foreign to the header on the device.
    /// </summary>
    [Collection("DirectProcessHost")]
    public class FailedHeaderSync_Tests : IDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "litedb-header-sync-" + Guid.NewGuid().ToString("N"));
        private readonly Device _device = new Device();
        // As a sync reports it: on macOS the temporary folder is behind a link.
        private string Filename => Path.Combine(DatabaseFileIdentity.CanonicalPath(_directory), "data.db");

        public FailedHeaderSync_Tests() => Directory.CreateDirectory(_directory);

        public void Dispose()
        {
            NativeFileSync.SimulateErrno = null;
            WindowsFileRelease.DeleteDirectory(_directory);
        }

        // The rewritten header has the same bytes. Only the file's time tells the test that it was written.
        [UnixTheory]
        [InlineData(0, null)]
        [InlineData(1, null)]
        [InlineData(2, null)]
        [InlineData(2, "secret")]
        public void Commits_after_a_reopen_survive_a_power_loss(int failedSync, string password)
        {
            _device.HeaderPage = password == null ? 0 : 1;
            NativeFileSync.SimulateErrno = _device.Sync;
            var db = Open(Filename, password);
            db.GetCollection("rows").Insert(Row(1));
            _device.FailDataSync = failedSync;
            Record.Exception(db.Dispose);
            _device.FailDataSync.Should().Be(0, "the close checkpoint must have met the failure");

            using (db = Open(Filename, password))
            {
                for (var id = 2; id < 6; id++) db.GetCollection("rows").Insert(Row(id));
                var after = Path.Combine(_directory, "after.db");
                _device.CopyTo(Filename, after);
                NativeFileSync.SimulateErrno = null;
                using var recovered = Open(after, password);
                recovered.GetCollection("rows").FindAll().Select(x => x["_id"].AsInt32).Should().Equal(1, 2, 3, 4, 5);
            }
        }

        private static LiteDatabase Open(string filename, string password) =>
            new LiteDatabase(new ConnectionString { Filename = filename, Password = password });

        private static BsonDocument Row(int id) => new BsonDocument { ["_id"] = id, ["payload"] = new string('x', 5000) };

        /// <summary>
        /// What a device holds when a sync writes only the blocks that were written since the last one, failed or not.
        /// A block counts as written when its file was written and the test cannot tell better: when its bytes changed,
        /// or, for the header, when the file's time did.
        /// </summary>
        private sealed class Device
        {
            private const int Block = 4096;
            private readonly Dictionary<string, byte[]> _saved = new Dictionary<string, byte[]>(), _seen = new Dictionary<string, byte[]>();
            private static readonly DateTime Untouched = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            internal int FailDataSync;
            /// <summary>An encrypted file starts with the page of its salt.</summary>
            internal int HeaderPage;

            internal int Sync(string path)
            {
                lock (_saved)
                {
                    var now = TempFile.ReadAllBytesShared(path);
                    var time = File.GetLastWriteTimeUtc(path);
                    File.SetLastWriteTimeUtc(path, Untouched);
                    _seen.TryGetValue(path, out var seen);
                    _saved.TryGetValue(path, out var saved);
                    var written = time != Untouched;
                    _seen[path] = now;
                    if (FailDataSync > 0 && Path.GetFileName(path) == "data.db" && --FailDataSync == 0) return 5;
                    var next = new byte[now.Length];
                    for (var at = 0; at < now.Length; at += Block)
                    {
                        var length = Math.Min(Block, now.Length - at);
                        var dirty = saved == null || seen == null || at + length > saved.Length || at + length > seen.Length ||
                            (written && at / Constants.PAGE_SIZE == HeaderPage) || !now.Skip(at).Take(length).SequenceEqual(seen.Skip(at).Take(length));
                        Buffer.BlockCopy(dirty ? now : saved, at, next, at, length);
                    }
                    _saved[path] = next;
                    return 0;
                }
            }

            internal void CopyTo(string source, string target)
            {
                File.WriteAllBytes(target, _saved[source]);
                File.WriteAllBytes(FileHelper.GetLogFile(target), _saved[FileHelper.GetLogFile(source)]);
            }
        }
    }
}
