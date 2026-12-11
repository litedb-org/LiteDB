#if NET8_0_OR_GREATER
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Tests;
using Xunit;
using Xunit.Abstractions;

namespace LiteDB.Internals
{
    public enum LingerNext { Writable, ReadOnly, Expire }

    /// <summary>
    /// Files changed while a one-file Shared participant lingers (design v2.1 section 4.4).
    /// Every case asserts what the next reader sees and what a cold open of the files finds
    /// after every participant is gone. A refusal by Windows sharing semantics is an
    /// acceptable outcome of the change itself; the test then proves nothing was lost.
    /// </summary>
    public abstract class SharedLingerReuseFixture : IDisposable
    {
        // Expire variants: the drain waits here until the test has changed the files (review T-4).
        private readonly ManualResetEventSlim _drainGate = new ManualResetEventSlim();

        protected readonly ITestOutputHelper _output;
        // Set by the encrypted variants before any file is created (review N1).
        protected string _password;
        protected readonly string _directory = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-reuse-" + Guid.NewGuid().ToString("N"));
        protected readonly string _foreign = Path.Combine(SharedMappedDirectory.Root, "litedb-linger-foreign-" + Guid.NewGuid().ToString("N"));
        protected string Filename => Path.Combine(_directory, "test.db");
        protected string Log => FileHelper.GetLogFile(Filename);
        protected string Shm => SharedMemoryAuthority.PathFor(Filename);

        protected SharedLingerReuseFixture(ITestOutputHelper output)
        {
            _output = output;
            Directory.CreateDirectory(_directory);
            Directory.CreateDirectory(_foreign);
        }

        protected static SharedEngine Engine(LiteDatabase db) => (SharedEngine)typeof(LiteDatabase)
            .GetField("_engine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(db);

        protected ConnectionString Connection(int linger, bool readOnly = false, string filename = null) => new ConnectionString
        {
            Filename = filename ?? Filename, Connection = ConnectionType.Shared, SharedOneFile = true,
            SharedLinger = linger, ReadOnly = readOnly, Password = _password
        };

        // The Expire drain is held at its validation, so a short interval cannot race the change.
        protected static int Interval(LingerNext next) => next == LingerNext.Expire ? 50 : 60000;

        protected static string[] Docs(LiteDatabase db) => db.GetCollection("docs").FindAll()
            .Select(doc => doc["_id"].AsInt32 + "=" + doc["value"].AsString).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        /// <summary>Row 1 through a synchronous close; returns the complete data file of that state.</summary>
        protected byte[] SeedOlderCopy()
        {
            using (var db = new LiteDatabase(Connection(0)))
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "saved" });
            File.Exists(Log).Should().BeFalse("a synchronous last close truncates and removes the WAL");
            return TempFile.ReadAllBytesShared(Filename);
        }

        /// <summary>A different database: row 1 has another value, row 9 exists only there.</summary>
        protected byte[] ForeignDatabase()
        {
            var path = Path.Combine(_foreign, "other.db");
            using (var db = new LiteDatabase(new ConnectionString { Filename = path, Password = _password }))
            {
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 1, ["value"] = "other" });
                db.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 9, ["value"] = "foreign" });
            }
            return File.ReadAllBytes(path);
        }

        /// <summary>
        /// A write request commits row 2, then a read request on the same kind of connection
        /// the next request uses. The participant is idle afterwards.
        /// </summary>
        private protected SharedMemoryReaderTable Linger(LingerNext next, Action<LiteDatabase> moreWrites = null, Action whileReading = null)
        {
            if (next == LingerNext.Expire)
                SharedIdleStamp.IdleStampStage = (stage, _) =>
                {
                    if (stage == "validating" && !_drainGate.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Drain gate was not opened.");
                };
            // Setup only: with linger off the write closes synchronously, so the idle period under
            // test is the reader's. (Since S2 a write request with linger on would linger itself.)
            using (var writer = new LiteDatabase(Connection(0)))
            {
                writer.GetCollection("docs").Insert(new BsonDocument { ["_id"] = 2, ["value"] = "newer" });
                moreWrites?.Invoke(writer);
            }
            SharedMemoryReaderTable table;
            using (var reader = new LiteDatabase(Connection(Interval(next), next == LingerNext.ReadOnly)))
            {
                for (var i = 0; i < 3; i++) reader.GetCollection("docs").FindById(2)["value"].AsString.Should().Be("newer");
                table = Engine(reader).MappedReaderTable;
                whileReading?.Invoke();
            }
            table.Closed.Should().BeFalse("a read request leaves the participant lingering");
            return table;
        }

        /// <summary>What the next request of this process sees.</summary>
        private protected string[] Observe(LingerNext next, SharedMemoryReaderTable table, bool coordinated = false)
        {
            if (next == LingerNext.Expire)
            {
                // F10: the drain of an idle participant writes neither the data file nor its WAL.
                var before = Fingerprint();
                _drainGate.Set();
                SpinWait.SpinUntil(() => table.Closed, TimeSpan.FromSeconds(10)).Should().BeTrue();
                if (!coordinated) Fingerprint().Should().Be(before, "an idle drain writes neither the data file nor its WAL");
                else (!File.Exists(Log) || new FileInfo(Log).Length == 0).Should().BeTrue("a coordinated drain checkpoints and truncates");
                SharedIdleStamp.IdleStampStage = null;
                using var cold = new LiteDatabase(Connection(0));
                return Docs(cold);
            }
            using var db = new LiteDatabase(Connection(Interval(next), next == LingerNext.ReadOnly));
            return Docs(db);
        }

        protected string Fingerprint() => Hash(Filename) + "|" + Hash(Log);

        private static string Hash(string path)
        {
            if (!File.Exists(path)) return "missing";
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(TempFile.ReadAllBytesShared(path)));
        }

        /// <summary>The files alone, after every participant of this process is gone.</summary>
        protected string[] Cold()
        {
            LiteDatabase.ReleaseAllIdle();
            using var db = new LiteDatabase(new ConnectionString { Filename = Filename, Password = _password });
            return Docs(db);
        }

        protected bool Change(Action change)
        {
            try
            {
                change();
                return true;
            }
            catch (Exception error) when (WindowsFileRelease.IsWindows && (error is IOException || error is UnauthorizedAccessException))
            {
                _output.WriteLine("Windows refused the change while the participant lingers: " + error.Message);
                return false;
            }
        }

        /// <summary>Truncate and rewrite the same file, restoring its modification time.</summary>
        protected static void OverwriteInPlace(string path, byte[] bytes)
        {
            var modified = File.GetLastWriteTimeUtc(path);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                stream.SetLength(0);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.SetLastWriteTimeUtc(path, modified);
        }

        private protected void Refused(LingerNext next, SharedMemoryReaderTable table, params string[] expected)
        {
            Observe(next, table).Should().Equal(expected);
            Cold().Should().Equal(expected);
        }

        protected static string Outcome(Func<string[]> read)
        {
            try { return "rows:" + string.Join(",", read()); }
            catch (Exception error) { return "error:" + error.GetType().Name; }
        }

        public virtual void Dispose()
        {
            _drainGate.Set();
            SharedIdleStamp.IdleStampStage = null;
            SharedMemoryFinalClose.FinalCloseStage = null;
            LiteDatabase.ReleaseAllIdle();
            WindowsFileRelease.DeleteDirectory(_directory);
            WindowsFileRelease.DeleteDirectory(_foreign);
        }
    }
}
#endif
