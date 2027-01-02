#if NET8_0_OR_GREATER
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;

namespace LiteDB.Client.Coordinated
{
    /// <summary>
    /// Experimental coordinator wire format: each message is a little-endian
    /// length followed by one BSON document. Requests carry "op"; replies carry
    /// "ok" and either "r" or the error fields "code", "type" and "message".
    /// </summary>
    internal static class CoordinatorProtocol
    {
        /// <summary>Largest message a peer accepts. Settable only by tests.</summary>
        internal static int MaxMessageBytes { get; set; } = 64 * 1024 * 1024;

        /// <summary>
        /// Containers of a message around a document of the caller, with room to spare: the deepest document that a database
        /// can read passes.
        /// </summary>
        private const int EnvelopeDepth = 8;

        private const int MaxDepth = BufferReader.MAX_BSON_NESTING_DEPTH + EnvelopeDepth;

        /// <summary>Whether a value has more than <paramref name="left"/> nested containers.</summary>
        private static bool IsDeeper(BsonValue value, int left)
        {
            if (!value.IsDocument && !value.IsArray) return false;
            if (left == 0) return true;
            if (value.IsArray) return value.AsArray.Any(item => IsDeeper(item, left - 1));
            return value.AsDocument.Values.Any(item => IsDeeper(item, left - 1));
        }

        /// <summary>
        /// Longest Unix domain socket path, excluding the terminating NUL: sun_path is
        /// 104 bytes on macOS and the BSDs and 108 on Linux; the smaller bound is used.
        /// </summary>
        internal const int MaxUnixSocketPath = 103;

        /// <summary>
        /// The coordinator's pipe name. On Unix .NET binds a domain socket at
        /// <c>$TMPDIR/CoreFxPipe_&lt;name&gt;</c>, which must fit sun_path: macOS's per-user
        /// TMPDIR alone is about 50 characters, so the full 40-digit hash did not fit.
        /// Unix names keep 24 hex digits (96 bits; a collision needs two databases of one
        /// user on one machine, about 2^-48 even for 2^24 of them). When the temp path is
        /// still too long, a rooted name under /tmp is used, which .NET binds verbatim.
        /// </summary>
        internal static string PipeName(string filename) =>
            PipeName(filename, RuntimeInformation.IsOSPlatform(OSPlatform.Windows), Path.GetTempPath());

        internal static string PipeName(string filename, bool windows, string tempPath)
        {
            var hash = SharedMutexNameFactory.CreateUsingSha1(filename);
            if (windows) return "litedb-coord-" + hash;
            var name = "lc-" + hash.Substring(0, 24);
            if (Fits(Path.Combine(tempPath, "CoreFxPipe_" + name))) return name;
            var rooted = "/tmp/" + name;
            if (Fits(rooted)) return rooted;
            throw new LiteException(0, $"The coordinator socket path '{rooted}' exceeds {MaxUnixSocketPath} bytes.");
        }

        /// <summary>The socket file .NET creates for <paramref name="pipeName"/> on Unix.</summary>
        internal static string UnixEndpoint(string pipeName) =>
            Path.IsPathRooted(pipeName) ? pipeName : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipeName);

        private static bool Fits(string path) => Encoding.UTF8.GetByteCount(path) <= MaxUnixSocketPath;

        /// <summary>The status page's file name; it lives in the temp directory, where length is not limited.</summary>
        internal static string PageName(string filename) =>
            "litedb-coord-" + SharedMutexNameFactory.CreateUsingSha1(filename) + ".page";

        internal static string MutexName(string filename) =>
            "coord-" + SharedMutexNameFactory.CreateUsingSha1(filename);

        internal static void Write(Stream stream, BsonDocument message) => Write(stream, Frame(message));

        internal static void Write(Stream stream, byte[] frame)
        {
            stream.Write(frame, 0, frame.Length);
            stream.Flush();
        }

        /// <summary>Send an answer, or why it cannot be sent: a session never ends its process.</summary>
        internal static void Reply(Stream stream, BsonDocument reply)
        {
            byte[] frame;
            try { frame = Frame(reply); }
            catch (Exception ex) { frame = Frame(Error(new LiteException(0, $"The coordinator's answer could not be sent ({ex.GetType().Name})."))); }
            Write(stream, frame);
        }

        /// <summary>The bytes of a message. Fails before anything is sent, for example on text that is not valid UTF-16.</summary>
        internal static byte[] Frame(BsonDocument message)
        {
            // The other side reads no deeper and no larger document. What is not sent fails alone.
            if (IsDeeper(message, MaxDepth))
                throw new LiteException(0, $"A message to or from the coordinator is nested more than {MaxDepth} levels deep.");
            var body = BsonSerializer.Serialize(message);
            if (body.Length > Constants.MAX_DOCUMENT_SIZE)
                throw new LiteException(0, $"A message to or from the coordinator has {body.Length} bytes, more than the limit of {Constants.MAX_DOCUMENT_SIZE}.");
            var frame = new byte[4 + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
            Buffer.BlockCopy(body, 0, frame, 4, body.Length);
            return frame;
        }

        /// <summary>Read one message. A closed pipe surfaces as <see cref="EndOfStreamException"/>.</summary>
        internal static BsonDocument Read(Stream stream, TimeSpan? timeout = null)
        {
            using var cancel = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : null;
            var token = cancel?.Token ?? CancellationToken.None;
            var header = new byte[4];
            ReadExactly(stream, header, token);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length <= 0 || length > MaxMessageBytes)
                throw new IOException($"Invalid coordinator message length {length}.");
            var body = new byte[length];
            ReadExactly(stream, body, token);
            // As a lost connection: it is out of step, and the code of this error could stop the coordinator's engine.
            try
            {
                using var reader = new BufferReader(body);
                return reader.ReadDocument(containerDepth: 1 - EnvelopeDepth).GetValue();
            }
            catch (Exception ex) { throw new IOException("A message to or from the coordinator could not be read: " + ex.Message, ex); }
        }

        private static void ReadExactly(Stream stream, byte[] buffer, CancellationToken token)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                int read;
                try { read = stream.ReadAsync(buffer, offset, buffer.Length - offset, token).GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { throw new TimeoutException("The coordinator peer did not answer in time."); }
                if (read == 0) throw new EndOfStreamException("The coordinator connection was closed.");
                offset += read;
            }
        }

        internal static BsonDocument Ok(BsonValue result = null) =>
            new BsonDocument { ["ok"] = true, ["r"] = result ?? BsonValue.Null };

        internal static BsonDocument Error(Exception ex) => new BsonDocument
        {
            ["ok"] = false,
            ["code"] = ex is LiteException lite ? lite.ErrorCode : 0,
            ["type"] = ex.GetType().FullName,
            ["message"] = ex.Message
        };

        /// <summary>Return the reply's result or rethrow the coordinator's error.</summary>
        internal static BsonValue Result(BsonDocument reply)
        {
            if (reply["ok"].AsBoolean) return reply["r"];
            var type = reply["type"].AsString;
            var message = reply["message"].AsString;
            if (type == typeof(LiteException).FullName || type.StartsWith("LiteDB.", StringComparison.Ordinal))
                throw new LiteException(reply["code"].AsInt32, message);
            if (type == typeof(ArgumentException).FullName || type == typeof(ArgumentNullException).FullName)
                throw new ArgumentException(message);
            if (type == typeof(NotSupportedException).FullName) throw new NotSupportedException(message);
            if (type == typeof(InvalidOperationException).FullName) throw new InvalidOperationException(message);
            throw new LiteException(0, $"{type}: {message}");
        }

        internal static BsonValue Expression(BsonExpression expression) => expression == null
            ? BsonValue.Null
            : new BsonDocument { ["s"] = expression.Source, ["p"] = expression.Parameters ?? new BsonDocument() };

        internal static BsonExpression Expression(BsonValue value) => value.IsNull
            ? null
            : BsonExpression.Create(value["s"].AsString, value["p"].AsDocument);

        private static bool IsVector(Query query) => query.HasVectorFilter || query.VectorFilter != null || query.VectorScore != null;

        /// <summary>
        /// What cannot be read over the pipe, or not as the caller means it: a vector query, and a file, whose relative name
        /// belongs to the process that asks.
        /// </summary>
        internal static bool OnlyLocal(string collection, Query query) =>
            IsVector(query) || collection.StartsWith("$file", StringComparison.OrdinalIgnoreCase);

        internal static BsonDocument QueryToBson(Query query)
        {
            if (IsVector(query))
                throw new NotSupportedException("Vector queries inside a coordinated transaction are not supported by the experimental coordinator.");
            return new BsonDocument
            {
                ["select"] = Expression(query.Select),
                ["includes"] = new BsonArray(query.Includes.Select(Expression)),
                ["where"] = new BsonArray(query.Where.Select(Expression)),
                ["orderBy"] = new BsonArray(query.OrderBy.Select(x => new BsonDocument { ["e"] = Expression(x.Expression), ["o"] = x.Order })),
                ["groupBy"] = Expression(query.GroupBy),
                ["having"] = Expression(query.Having),
                ["offset"] = query.Offset,
                ["limit"] = query.Limit,
                ["forUpdate"] = query.ForUpdate,
                ["into"] = query.Into == null ? BsonValue.Null : query.Into,
                ["intoAutoId"] = (int)query.IntoAutoId,
                ["explain"] = query.ExplainPlan
            };
        }

        internal static Query QueryFromBson(BsonDocument value)
        {
            var query = new Query
            {
                Select = Expression(value["select"]) ?? BsonExpression.Root,
                GroupBy = Expression(value["groupBy"]),
                Having = Expression(value["having"]),
                Offset = value["offset"].AsInt32,
                Limit = value["limit"].AsInt32,
                ForUpdate = value["forUpdate"].AsBoolean,
                Into = value["into"].IsNull ? null : value["into"].AsString,
                IntoAutoId = (BsonAutoId)value["intoAutoId"].AsInt32,
                ExplainPlan = value["explain"].AsBoolean
            };
            query.Includes.AddRange(value["includes"].AsArray.Select(Expression));
            query.Where.AddRange(value["where"].AsArray.Select(Expression));
            query.OrderBy.AddRange(value["orderBy"].AsArray.Select(x => new QueryOrder(Expression(x["e"]), x["o"].AsInt32)));
            return query;
        }

        internal static BsonArray Rows(IBsonDataReader reader)
        {
            var rows = new BsonArray();
            using (reader)
            {
                while (reader.Read()) rows.Add(reader.Current);
            }
            return rows;
        }

        internal static List<BsonValue> Values(BsonValue array) => array.AsArray.ToList();

        /// <summary>
        /// Upper bound for the rows of one query reply frame. A result is sent as several
        /// frames, so a large one never exceeds the per-message limit the peer enforces.
        /// Settable only by tests.
        /// </summary>
        internal static int MaxRowChunkBytes { get; set; } = 8 * 1024 * 1024;

        /// <summary>Split rows into consecutive chunks of at most <see cref="MaxRowChunkBytes"/> (one oversized row per chunk).</summary>
        internal static List<BsonArray> Chunk(BsonArray rows)
        {
            var chunks = new List<BsonArray>();
            var current = new BsonArray();
            var bytes = 0;
            foreach (var row in rows)
            {
                var size = row.GetBytesCount(true);
                if (current.Count > 0 && bytes + size > MaxRowChunkBytes)
                {
                    chunks.Add(current);
                    current = new BsonArray();
                    bytes = 0;
                }
                current.Add(row);
                bytes += size;
            }
            chunks.Add(current);
            return chunks;
        }
    }
}
#endif
