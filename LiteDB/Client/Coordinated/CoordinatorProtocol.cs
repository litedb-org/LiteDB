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
        /// <summary>
        /// Largest message a peer sends or accepts: a message is one BSON document, and a larger one cannot be decoded.
        /// Settable only by tests.
        /// </summary>
        internal static int MaxMessageBytes { get; set; } = Constants.MAX_DOCUMENT_SIZE;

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

        /// <summary>
        /// Encode one message. One that cannot be encoded, or that is larger than the peer accepts, fails here
        /// before a byte is sent, so both sides stay in step.
        /// </summary>
        internal static byte[] Frame(BsonDocument message)
        {
            if (message.GetBytesCount(true) > MaxMessageBytes) throw LiteException.DocumentSizeExceeded(MaxMessageBytes);
            var body = BsonSerializer.Serialize(message);
            var kinds = DateKindsElement(message);
            if (body.Length + kinds.Length > MaxMessageBytes) throw LiteException.DocumentSizeExceeded(MaxMessageBytes);
            var frame = new byte[4 + body.Length + kinds.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length + kinds.Length);
            Buffer.BlockCopy(body, 0, frame, 4, body.Length);
            if (kinds.Length > 0)
            {
                // append the element to the document, which starts with its length and ends with a zero
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), body.Length + kinds.Length);
                kinds.CopyTo(frame, 4 + body.Length - 1);
                frame[frame.Length - 1] = 0;
            }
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
                // The message wraps documents, which adds levels; the engine checks what it is asked to write.
                var message = BsonSerializer.DeserializeStored(body);
                ReadDateKinds(message);
                return message;
            }
            catch (Exception ex) when (!(ex is IOException)) { throw new IOException("A message to or from the coordinator could not be read: " + ex.Message, ex); }
        }

        /// <summary>
        /// BSON stores only the instant of a date, but HOUR(@0), an index on HOUR($.t) and the caller of a query with
        /// UtcDate also need to know whether it is UTC. "utc" says it: true for every date, or one byte per date
        /// in the order of the message. Without it, all dates are local.
        /// </summary>
        private const string DateKinds = "utc";

        /// <summary>The element with the kinds as BSON, or nothing if all dates are local.</summary>
        private static byte[] DateKindsElement(BsonDocument message)
        {
            var kinds = new List<byte>();
            VisitDates(message, date => { kinds.Add(date.AsDateTime.Kind == DateTimeKind.Utc ? (byte)1 : (byte)0); return false; });
            if (!kinds.Contains(1)) return Array.Empty<byte>();
            var element = BsonSerializer.Serialize(new BsonDocument
            {
                [DateKinds] = kinds.Contains(0) ? new BsonValue(kinds.ToArray()) : new BsonValue(true)
            });
            return element.AsSpan(4, element.Length - 5).ToArray();
        }

        /// <summary>Min/max values have no kind in a document. All others count, in the order in which they are written.</summary>
        private static bool HasKind(BsonValue value) =>
            value.IsDateTime && value.StoredUtc != DateTime.MinValue && value.StoredUtc != DateTime.MaxValue;

        /// <summary>
        /// Visits every date that has a kind in the order of the message, which can hold documents of any depth. A date
        /// for which <paramref name="toUtc"/> returns true becomes a UTC date.
        /// </summary>
        private static void VisitDates(BsonDocument message, Func<BsonValue, bool> toUtc)
        {
            var changes = new List<(BsonValue Container, string Key, int Index, BsonValue Date)>();
            var walk = new ContainerWalk(message);
            do
            {
                while (walk.Next(out var key, out var value))
                {
                    if (value.IsDocument || value.IsArray) walk.Enter(value);
                    else if (HasKind(value) && toUtc(value)) changes.Add((walk.Container, key, walk.ArrayIndex, value.UtcInstant));
                }
            }
            while (walk.Leave());

            foreach (var change in changes)
            {
                if (change.Key == null) change.Container.AsArray[change.Index] = change.Date;
                else change.Container.AsDocument[change.Key] = change.Date;
            }
        }

        private static void ReadDateKinds(BsonDocument message)
        {
            if (!message.TryGetValue(DateKinds, out var value)) return;
            message.Remove(DateKinds);
            var kinds = value.IsBinary ? value.AsBinary : null;
            var next = 0;
            VisitDates(message, date =>
            {
                if (kinds == null) return true;
                // a session ends on an IOException; any other exception would end the coordinator's process
                if (next == kinds.Length) throw new IOException("Invalid coordinator message: it has more dates than date kinds.");
                return kinds[next++] == 1;
            });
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

        internal static BsonValue Expression(BsonExpression expression)
        {
            if (expression == null) return BsonValue.Null;

            var result = new BsonDocument { ["s"] = expression.ExactSource, ["p"] = expression.Parameters ?? new BsonDocument() };

            // the names that Query.And and Query.Or gave to @key
            if (expression.GroupKeyAliases?.Count > 0) result["k"] = new BsonArray(expression.GroupKeyAliases.Select(x => new BsonValue(x)));

            return result;
        }

        internal static BsonExpression Expression(BsonValue value)
        {
            if (value.IsNull) return null;

            var expression = BsonExpression.Create(value["s"].AsString, value["p"].AsDocument);

            if (value["k"].IsArray) expression.GroupKeyAliases = new HashSet<string>(value["k"].AsArray.Select(x => x.AsString), StringComparer.OrdinalIgnoreCase);

            return expression;
        }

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
                ["explain"] = query.ExplainPlan,
                // The client applies its own ReadTransform, as it does for a snapshot. It never sees what INTO copies.
                ["stored"] = query.Into == null,
                ["inStateOf"] = query.InStateOf == null ? BsonValue.Null : query.InStateOf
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
                ExplainPlan = value["explain"].AsBoolean,
                // Not left to the client: a copy keeps the transform of the coordinator.
                SkipReadTransform = value["stored"] == true && value["into"].IsNull,
                InStateOf = value["inStateOf"].IsNull ? null : value["inStateOf"].AsString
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

        /// <summary>One frame of a query reply.</summary>
        internal static BsonDocument RowsFrame(BsonArray rows, bool more)
        {
            var frame = new BsonDocument { ["rows"] = rows, ["more"] = more };
            // The mapper unwraps a projected value by a flag that the document format does not have.
            var values = rows.Select(row => (byte)(row is BsonDocument document && document.IsProjectionValue ? 1 : 0)).ToArray();
            if (values.Any(flag => flag != 0)) frame["values"] = values;
            return frame;
        }

        internal static IEnumerable<BsonValue> RowsOf(BsonDocument frame)
        {
            var rows = frame["rows"].AsArray;
            var values = frame["values"].AsBinary;
            for (var i = 0; values != null && i < rows.Count; i++)
            {
                if (values[i] != 0) rows[i].AsDocument.IsProjectionValue = true;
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

        /// <summary>What an array adds to each row at most: the type, an index of up to ten digits and its terminator.</summary>
        private const int RowOverhead = 12;

        /// <summary>Split rows into consecutive chunks of at most <see cref="MaxRowChunkBytes"/> (one oversized row per chunk).</summary>
        internal static List<BsonArray> Chunk(BsonArray rows)
        {
            var chunks = new List<BsonArray>();
            var current = new BsonArray();
            var bytes = 0L;
            foreach (var row in rows)
            {
                var size = (long)row.GetBytesCount(true) + RowOverhead;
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
