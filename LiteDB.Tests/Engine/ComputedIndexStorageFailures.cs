using System;
using System.IO;
using System.Linq;
using LiteDB.Engine;
using LiteDB.Internals;
using static LiteDB.Tests.Engine.OrderedIndexFixtures;

namespace LiteDB.Tests.Engine
{
    /// <summary>Streams that refuse or fail writes and syncs, for the rebuild of computed indexes (#3191).</summary>
    internal static class ComputedIndexStorageFailures
    {
        internal static readonly bool Windows = Path.DirectorySeparatorChar == '\\';

        internal static LiteDatabase Open(Stream data, Stream log, string password) =>
            new LiteDatabase(new LiteEngine(ComputedIndexMigrationFaults_Tests.Settings(data, log, password)));

        internal static void CheckpointEveryCommit(TempFile file, string password) =>
            IndexMigrationFixtures.Rewrite(file.Filename, password, header =>
                Array.Copy(BitConverter.GetBytes(1), 0, header, EnginePragmas.P_CHECKPOINT, 4));

        // Only one key per document is stored, but each document now gives many.
        internal static TempFile Growing(string password) => Create(password, engine =>
        {
            BsonDocument Document(int i, int names) => new BsonDocument
                { ["_id"] = i, ["Names"] = new BsonArray(Enumerable.Range(1, names).Select(n => (BsonValue)("n" + i + "-" + n))) };
            engine.Insert("rows", Enumerable.Range(1, 200).Select(i => Document(i, 1)), BsonAutoId.Int32);
            engine.EnsureIndex("rows", "upper", "MAP($.Names[*] => UPPER(@))", false);
            for (var i = 1; i <= 200; i++) ReplaceDocument(engine, "rows", Document(i, 20));
        });

        internal static FailingStream Failing(TempFile file)
        {
            var stream = new FailingStream();
            var bytes = File.ReadAllBytes(file.Filename);
            stream.Write(bytes, 0, bytes.Length);
            stream.Position = 0;
            return stream;
        }

        internal static IOException Error(int code, string reason = "Injected storage failure") =>
            new IOException(reason, Windows ? unchecked((int)0x80070000) | code : code);

        /// <summary>A caller's stream may sync in any flush.</summary>
        internal sealed class SyncingFile : FileStream
        {
            internal bool Fails = true;
            internal SyncingFile(string name) : base(name, FileMode.Create, FileAccess.ReadWrite) { }
            public override void Flush() => this.Flush(true);
            public override void Flush(bool flushToDisk)
            {
                if (Fails) throw Error(Windows ? 0x70 : 28);
                base.Flush(flushToDisk);
            }
        }

        internal sealed class SyncingStream : MemoryStream
        {
            public override void Flush() => throw Error(Windows ? 0x70 : 28);
        }

        internal sealed class FailingStream : MemoryStream, IDurableStream
        {
            internal int WriteError, SyncError, Failures;
            internal bool FailOnce;
            internal string Reason = "Injected storage failure";
            internal Exception SyncException;
            internal long Quota = long.MaxValue;

            public override void Write(byte[] buffer, int offset, int count)
            {
                this.Fail(WriteError);
                // Like a disk: a longer length is accepted, the write behind the last free block is not.
                if (this.Position + count > Quota) this.Fail(Windows ? 0x70 : 28);
                base.Write(buffer, offset, count);
            }

            public void FlushToDisk()
            {
                var error = SyncException;
                SyncException = null;
                if (error != null) throw error;
                this.Fail(SyncError);
            }

            private void Fail(int code)
            {
                if (code == 0) return;
                if (Failures++ != 0 && FailOnce) return;
                throw Error(code, Reason);
            }
        }
    }
}
