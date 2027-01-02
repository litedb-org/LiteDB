#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.Engine;
using static LiteDB.Client.Coordinated.CoordinatorProtocol;

namespace LiteDB.Client.Coordinated
{
    internal sealed partial class CoordinatorHost
    {
        // Every level uses stack of this process, and an overflow would end it.
        internal const int MAX_NESTED_SOURCES = 100;

        [ThreadStatic]
        private static int _nestedSources;

        private BsonValue Execute(Stream stream, string op, BsonDocument r)
        {
            switch (op)
            {
                case "hello": return Environment.ProcessId;
                case "begin": return this.Run(e => e.BeginTrans());
                case "commit": return this.Run(e => e.Commit());
                case "rollback": return this.Run(e => e.Rollback());
                case "checkpoint": return this.Run(e => e.Checkpoint());
                case "insert": return this.Run(e => e.Insert(r["c"].AsString, this.Pull(stream), (BsonAutoId)r["a"].AsInt32));
                case "upsert": return this.Run(e => e.Upsert(r["c"].AsString, this.Pull(stream), (BsonAutoId)r["a"].AsInt32));
                case "update": return this.Run(e => e.Update(r["c"].AsString, this.Pull(stream)));
                case "updateMany":
                    return this.Run(e => e.UpdateMany(r["c"].AsString, Expression(r["t"]), Expression(r["p"])));
                case "delete": return this.Run(e => e.Delete(r["c"].AsString, Values(r["ids"])));
                case "deleteMany": return this.Run(e => e.DeleteMany(r["c"].AsString, Expression(r["p"])));
                case "dropCollection": return this.Run(e => e.DropCollection(r["n"].AsString));
                case "rename": return this.Run(e => e.RenameCollection(r["n"].AsString, r["nn"].AsString));
                case "ensureIndex":
                    return this.Run(e => e.EnsureIndex(r["c"].AsString, r["n"].AsString, Expression(r["e"]), r["u"].AsBoolean));
                case "dropIndex": return this.Run(e => e.DropIndex(r["c"].AsString, r["n"].AsString));
                case "pragma": return this.Run(e => e.Pragma(r["n"].AsString));
                case "setPragma": return this.Run(e => e.Pragma(r["n"].AsString, r["v"]));
                case "query":
                {
                    var (rows, collection) = this.Run(e =>
                    {
                        var reader = e.Query(r["c"].AsString, QueryFromBson(r["q"].AsDocument));
                        var name = reader.Collection;
                        return (Rows(reader), name);
                    });
                    // Send all but the last chunk here, outside the gate; the caller writes the last.
                    var chunks = Chunk(rows);
                    for (var i = 0; i < chunks.Count - 1; i++)
                        Write(stream, Ok(RowsFrame(chunks[i], more: true)));
                    var last = RowsFrame(chunks[chunks.Count - 1], more: false);
                    last["c"] = collection ?? (BsonValue)BsonValue.Null;
                    return last;
                }
                default: throw new NotSupportedException($"Unknown coordinator operation '{op}'.");
            }
        }

        private BsonDocument DispatchNested(Stream stream, BsonDocument message)
        {
            if (_nestedSources == MAX_NESTED_SOURCES)
                return Error(new LiteException(0, $"Calls inside document sources are nested deeper than {MAX_NESTED_SOURCES} levels."));
            _nestedSources++;
            try { return this.Dispatch(stream, message); }
            finally { _nestedSources--; }
        }

        /// <summary>
        /// Stream the client's documents into the engine one at a time. Before
        /// pulling the next document, the previous one's final <c>_id</c> goes back,
        /// so the client's generated-ID handoff runs before its enumerator advances,
        /// exactly as with a local engine. Every client message is solicited, so an
        /// engine error simply replaces the next solicitation. The client's enumerator may use the
        /// database itself (FileStorage does): such a request arrives instead of the document and runs
        /// here, on the thread and in the transaction of the operation it belongs to.
        /// </summary>
        private IEnumerable<BsonDocument> Pull(Stream stream)
        {
            BsonDocument previous = null;
            while (true)
            {
                BsonDocument message;
                try
                {
                    Write(stream, new BsonDocument { ["next"] = true, ["id"] = previous?["_id"] ?? BsonValue.Null });
                    message = Read(stream);
                    while (message.ContainsKey("op"))
                    {
                        var reply = this.DispatchNested(stream, message);
#if DEBUG || TESTING
                        BeforeReply?.Invoke(message["op"].AsString);
#endif
                        if (reply != null) Write(stream, FrameReply(reply));
                        message = Read(stream);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is TimeoutException)
                {
                    // The client is gone, not the disk: the engine rolls the statement back and serves the others. An
                    // IOException would stop it. The session ends when the answer cannot be written.
                    throw new LiteException(0, ex, "The client was lost during the operation.");
                }
                if (message.ContainsKey("abort")) throw new LiteException(0, "The client aborted the operation: " + message["abort"].AsString);
                if (message.ContainsKey("end")) yield break;
                previous = message["doc"].AsDocument;
                yield return previous;
            }
        }
    }

    /// <summary>The peer's pipe failed; the session or client connection is unusable.</summary>
    internal sealed class CoordinatorLostException : IOException
    {
        internal CoordinatorLostException(Exception inner)
            : base("The coordinator connection was lost.", inner)
        {
        }
    }
}
#endif
