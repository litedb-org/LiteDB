using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Engine;
using LiteDB.Tests.Issues;
using Xunit;

namespace LiteDB.Tests.Internals
{
    /// <summary>The same as FailedSyncReopen_Tests on real files.</summary>
    [Collection(NativeFileSyncCollection.Name)]
    public class FailedSyncFiles_Tests
    {
        private static readonly DateTime Mark = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static LiteEngine Open(string file, string password) =>
            new LiteEngine(new EngineSettings { Filename = file, Password = password, BypassDirectHost = true });

        /// <summary>
        /// An engine opens a database with commits in its log, and its first sync of the log fails. The bytes may be
        /// missing on the device now, so that engine writes them again: the time stamp of the file, set at the failed
        /// sync, tells.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void The_log_is_written_again_after_the_first_sync_of_an_open_failed(string password)
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var db = new LiteDatabase(Open(file.Filename, password)))
            {
                db.Pragma("CHECKPOINT", 0);
                for (var i = 0; i < 5; i++) db.GetCollection("c").Insert(new BsonDocument { ["_id"] = i });
            }
            Assert.True(new FileInfo(log).Length > 0);
            var failed = false;
            NativeFileSync.SimulateErrno = path =>
            {
                if (failed || path != log) return 0;
                failed = true;
                File.SetLastWriteTimeUtc(log, Mark);
                return 5;
            };
            try
            {
                Assert.ThrowsAny<Exception>(() =>
                {
                    using var db = new LiteDatabase(Open(file.Filename, password));
                    db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 100 });
                });
                Assert.True(failed);
                Assert.NotEqual(Mark, File.GetLastWriteTimeUtc(log));
            }
            finally { NativeFileSync.SimulateErrno = null; }
        }

        /// <summary>
        /// A database on a stream of the application has its log in memory, so after a failed checkpoint nothing but the
        /// data file has its pages. A reopen that still sees them, a commit, and a power loss. The checkpoint syncs the
        /// space that it reserves first, and a commit that fails there has written nothing.
        /// </summary>
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public void Pages_of_a_failed_checkpoint_are_written_again_when_the_log_is_in_memory(int failedSync)
        {
            using var file = new TempFile();
            BsonDocument Row() => new BsonDocument { ["_id"] = 1, ["x"] = new string('x', 3000) };
            FileStream Open() => new FileStream(file.Filename, FileMode.OpenOrCreate, FileAccess.ReadWrite);
            var cache = new LinuxFileCache(file.Filename);
            var left = 0;
            DiskService.WrittenAgain = (path, start, count) => { if (path == file.Filename) cache.WrittenAgain(start, count); };
            NativeFileSync.SimulateErrno = path =>
            {
                if (path != file.Filename) return 0;
                cache.Writeback(left > 0 && --left == 0);
                return cache.Report();
            };
            try
            {
                using (var stream = Open())
                {
                    var db = new LiteDatabase(stream);
                    for (var i = 0; i < 8; i++) db.GetCollection("c" + i).Insert(Row());
                    left = failedSync;
                    var error = Record.Exception(() => db.GetCollection("c8").Insert(Row())); // a commit checkpoints here
                    Assert.Equal(failedSync != 0, error != null);
                    Assert.Equal(0, left);
                    Record.Exception(() => db.Dispose());
                }
                using (var stream = Open())
                using (var db = new LiteDatabase(stream)) db.GetCollection("later").Insert(Row());
                NativeFileSync.SimulateErrno = null;
                using var after = new LiteDatabase(new MemoryStream(cache.AfterPowerLoss()));
                for (var i = 0; i < (failedSync == 1 ? 8 : 9); i++) Assert.Equal(3000, after.GetCollection("c" + i).FindById(1)["x"].AsString.Length);
                Assert.Equal(failedSync != 1, after.CollectionExists("c8"));
                Assert.NotNull(after.GetCollection("later").FindById(1));
            }
            finally { NativeFileSync.SimulateErrno = null; DiskService.WrittenAgain = null; }
        }

        /// <summary>
        /// The application copied its database and never synced the copy. The sync of the space that the first checkpoint
        /// reserves loses it and says so once; the next one succeeds.
        /// </summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void The_file_is_written_again_after_the_sync_of_the_reserved_space_failed(string password)
        {
            using var file = new TempFile();
            LiteDatabase Open(Stream stream) => new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = stream, Password = password }));
            using var copy = new MemoryStream();
            using (var db = Open(copy)) db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1, ["x"] = new string('x', 30000) });
            File.WriteAllBytes(file.Filename, Array.Empty<byte>());
            var cache = new LinuxFileCache(file.Filename);
            File.WriteAllBytes(file.Filename, copy.ToArray());
            var lose = false;
            DiskService.WrittenAgain = (path, start, count) => { if (path == file.Filename) cache.WrittenAgain(start, count); };
            NativeFileSync.SimulateErrno = path =>
            {
                if (path != file.Filename) return 0;
                cache.Writeback(lose);
                lose = false;
                return cache.Report();
            };
            try
            {
                using (var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.ReadWrite))
                {
                    lose = true;
                    var db = Open(stream);
                    Assert.True(lose); // the open synced nothing
                    db.GetCollection("new").Insert(new BsonDocument { ["_id"] = 1 });
                    Assert.ThrowsAny<IOException>(() => db.Checkpoint());
                    Assert.False(lose);
                    Record.Exception(() => db.Dispose());
                }
                using (var stream = new FileStream(file.Filename, FileMode.Open, FileAccess.ReadWrite))
                using (var db = Open(stream)) db.GetCollection("later").Insert(new BsonDocument { ["_id"] = 1 });
                NativeFileSync.SimulateErrno = null;
                using var after = Open(new MemoryStream(cache.AfterPowerLoss()));
                Assert.Equal(30000, after.GetCollection("c").FindById(1)["x"].AsString.Length);
                Assert.False(after.CollectionExists("new"));
                Assert.NotNull(after.GetCollection("later").FindById(1));
            }
            finally { NativeFileSync.SimulateErrno = null; DiskService.WrittenAgain = null; }
        }

        /// <summary>The header that a checkpoint wrote over the old one: the next open trusts it when it can read it.</summary>
        [Theory]
        [InlineData(null)]
        [InlineData("secret")]
        public void The_header_is_written_again_after_the_data_sync_of_a_checkpoint_failed(string password)
        {
            using var file = new TempFile();
            var data = NativeFileSyncCollection.CanonicalPath(file.Filename);
            var again = new List<(long Start, int Count)>();
            using var engine = Open(file.Filename, password);
            using var db = new LiteDatabase(engine, disposeOnClose: false);
            db.CheckpointSize = 0;
            db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1 });
            DiskService.WrittenAgain = (path, start, count) => { if (path == data) again.Add((start, count)); };
            NativeFileSync.SimulateErrno = path => path == data ? 5 : 0;
            try
            {
                Assert.ThrowsAny<IOException>(() => db.Checkpoint());
                Assert.Contains((password == null ? 0L : 8192L, 8192), again);
            }
            finally { NativeFileSync.SimulateErrno = null; DiskService.WrittenAgain = null; }
        }

        /// <summary>
        /// 5.x was killed: its last commits are in the cache only, and a torn page behind them. The sync after that page is
        /// cut off fails, and nobody else knows that it did.
        /// </summary>
        [Fact]
        public void An_old_log_is_written_again_after_the_sync_that_trims_it_failed()
        {
            using var file = new TempFile();
            var log = NativeFileSyncCollection.LogPath(file.Filename);
            using (var data = new MemoryStream())
            using (var wal = new MemoryStream())
            {
                using (var db = new LiteDatabase(new LiteEngine(new EngineSettings { DataStream = data, LogStream = wal })))
                {
                    db.CheckpointSize = 0;
                    db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 1 });
                    db.Checkpoint();
                    db.GetCollection("c").Insert(new BsonDocument { ["_id"] = 2 });
                    using var dataCopy = new MemoryStream();
                    using var walCopy = new MemoryStream();
                    dataCopy.Write(data.ToArray(), 0, (int)data.Length);
                    walCopy.Write(wal.ToArray(), 0, (int)wal.Length);
                    LiteDB.Internals.ChecksumTestFiles.MakeLegacy(dataCopy, walCopy, null);
                    File.WriteAllBytes(file.Filename, dataCopy.ToArray());
                    File.WriteAllBytes(log, walCopy.ToArray());
                }
            }
            var length = new FileInfo(log).Length;
            Assert.True(length > 0);
            using (var torn = new FileStream(log, FileMode.Append)) torn.Write(new byte[4096], 0, 4096);
            var covered = 0L;
            var failed = false;
            DiskService.WrittenAgain = (path, start, count) => { if (path == log && start == covered) covered += count; };
            NativeFileSync.SimulateErrno = path =>
            {
                if (failed || path != log) return 0;
                failed = true;
                return 5;
            };
            try
            {
                Assert.ThrowsAny<IOException>(() => Open(file.Filename, null).Dispose());
                Assert.True(failed);
                Assert.Equal(length, covered);
            }
            finally { NativeFileSync.SimulateErrno = null; DiskService.WrittenAgain = null; }
            using var again = new LiteDatabase(file.Filename);
            Assert.Equal(2, again.GetCollection("c").Count());
        }

        /// <summary>A reader cannot write bytes again, so it must not be the one that gets the error of a failing device.</summary>
        [Fact]
        public void Opening_a_complete_encrypted_file_syncs_nothing()
        {
            using var file = new TempFile();
            var synced = new List<string>();
            NativeFileSync.SimulateErrno = path =>
            {
                if (Path.GetFileName(path) == Path.GetFileName(file.Filename)) synced.Add(path);
                return 0;
            };
            try
            {
                void Create(FileAccess access)
                {
                    using var stream = new AesStream("secret", new FileStream(file.Filename, FileMode.OpenOrCreate, access), allowRecovery: false);
                }
                Create(FileAccess.ReadWrite);
                Assert.Single(synced); // it wrote the salt
                Create(FileAccess.Read);
                Create(FileAccess.ReadWrite);
                Assert.Single(synced);
                using (var stream = new FileStream(file.Filename, FileMode.Open)) stream.SetLength(100); // a creation that was cut off
                Create(FileAccess.ReadWrite);
                Assert.Equal(2, synced.Count);
            }
            finally { NativeFileSync.SimulateErrno = null; }
        }
    }
}
