#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using static LiteDB.Client.Coordinated.CoordinatorProtocol;

namespace LiteDB.Client.Coordinated
{
    /// <summary>
    /// A process that is not the coordinator. Each thread uses its own pipe session,
    /// matching the engine's thread-bound transactions. Reads outside a transaction
    /// open a read-only snapshot engine on the files directly, after registering the
    /// snapshot with the coordinator over a separate lease connection.
    /// </summary>
    internal sealed partial class CoordinatorClient : IDisposable
    {
        private readonly string _pipeName;
        private readonly EngineSettings _settings;
        private readonly SharedReaderRegistry _registry;
        // Null when the coordinator publishes no status page: snapshots are granted over IPC.
        private readonly CoordinatorStatusPage _page;
        private readonly ThreadLocal<Session> _sessions = new ThreadLocal<Session>(trackAllValues: true);
        private readonly object _leaseLock = new object();
        private Stream _lease;
        private int _disposed;

        // Only tests read these counts. A 32-bit process does not align a long, which can make counting slow.
        internal int DirectReads;
        internal int IpcReads;
        internal int SnapshotOpens;

        private CoordinatorClient(string pipeName, EngineSettings settings)
        {
            _pipeName = pipeName;
            _settings = settings;
            _registry = new SharedReaderRegistry(settings.Filename, settings.SharedReaderFiles);
            _page = CoordinatorStatusPage.TryOpen(settings.Filename);
        }

        /// <summary>Connect and handshake; throws <see cref="TimeoutException"/> or <see cref="IOException"/> when no coordinator answers.</summary>
        internal static CoordinatorClient Connect(EngineSettings settings, TimeSpan timeout)
        {
            var client = new CoordinatorClient(PipeName(settings.Filename), settings);
            try
            {
                client.Call(new BsonDocument { ["op"] = "hello" }, timeout);
                return client;
            }
            catch (CoordinatorLostException ex)
            {
                client.Dispose();
                throw new IOException("No coordinator answered.", ex);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        internal BsonValue Call(BsonDocument request, TimeSpan? connectTimeout = null)
        {
            var session = this.GetSession(connectTimeout);
            try
            {
                Write(session.Stream, request);
                return Result(Read(session.Stream));
            }
            catch (Exception ex) when (IsPipeFailure(ex))
            {
                session.Dispose();
                throw new CoordinatorLostException(ex);
            }
        }

        /// <summary>Send documents one at a time; see <c>CoordinatorHost.Pull</c>.</summary>
        internal int Stream(BsonDocument header, IEnumerable<BsonDocument> docs)
        {
            // Before the coordinator hears of it: as on a local engine, an open transaction goes on.
            if (docs == null) throw new ArgumentNullException(nameof(docs));

            var session = this.GetSession(null);
            var stream = session.Stream;
            IEnumerator<BsonDocument> source = null;
            try
            {
                ExceptionDispatchInfo sourceError = null;
                try
                {
                    Write(stream, header);
                    BsonDocument previous = null;
                    while (true)
                    {
                        var message = Read(stream);
                        if (!message.ContainsKey("next")) return Result(message).AsInt32;
                        if (previous != null && !message["id"].IsNull) previous["_id"] = message["id"];
                        byte[] frame = null;
                        try
                        {
                            source ??= docs.GetEnumerator();
                            if (source.MoveNext())
                            {
                                previous = source.Current;
                                frame = Frame(new BsonDocument { ["doc"] = previous });
                            }
                            else
                            {
                                // Before "end", which commits: a source that fails here has failed the operation.
                                var finished = source;
                                source = null;
                                finished.Dispose();
                            }
                        }
                        catch (Exception ex)
                        {
                            // Let the engine roll the operation back, then report the caller's error. The coordinator
                            // waits for this message, so it must not carry the error's text, which may be too long to send.
                            sourceError = ExceptionDispatchInfo.Capture(ex);
                            Write(stream, new BsonDocument { ["abort"] = ex.GetType().FullName });
                            Read(stream);
                            break;
                        }
                        if (frame == null)
                        {
                            Write(stream, new BsonDocument { ["end"] = true });
                            return Result(Read(stream)).AsInt32;
                        }
                        Write(stream, frame);
                    }
                }
                catch (Exception ex) when (IsPipeFailure(ex))
                {
                    session.Dispose();
                    // The engine must learn of the loss, whatever the source reports now.
                    try { source?.Dispose(); }
                    catch (Exception) { }
                    source = null;
                    throw new CoordinatorLostException(ex);
                }
                // Outside the pipe's error handling: an IOException of the source is not a lost coordinator.
                sourceError.Throw();
                throw sourceError.SourceException;
            }
            finally
            {
                source?.Dispose();
            }
        }

        internal IBsonDataReader QueryOverIpc(string collection, Query query)
        {
            Interlocked.Increment(ref IpcReads);
            var session = this.GetSession(null);
            var rows = new List<BsonValue>();
            BsonDocument result;
            try
            {
                Write(session.Stream, new BsonDocument { ["op"] = "query", ["c"] = collection, ["q"] = QueryToBson(query) });
                // Large results arrive as several frames; see CoordinatorProtocol.Chunk.
                while (true)
                {
                    result = Result(Read(session.Stream)).AsDocument;
                    rows.AddRange(result["rows"].AsArray);
                    if (!result["more"].AsBoolean) break;
                }
            }
            catch (Exception ex) when (IsPipeFailure(ex))
            {
                session.Dispose();
                throw new CoordinatorLostException(ex);
            }
            return new BufferedDataReader(rows, result["c"].IsNull ? collection : result["c"].AsString);
        }

        private Session GetSession(TimeSpan? connectTimeout)
        {
            var session = _sessions.Value;
            if (session != null && !session.Broken) return session;
            session?.Dispose();
            session = new Session(this.OpenPipe(connectTimeout ?? TimeSpan.FromSeconds(5)));
            _sessions.Value = session;
            return session;
        }

        private Stream GetLeaseStream() => _lease ??= this.OpenPipe(TimeSpan.FromSeconds(5));

        private void DropLeaseStream()
        {
            _lease?.Dispose();
            _lease = null;
        }

        private Stream OpenPipe(TimeSpan timeout)
        {
            var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                pipe.Connect((int)timeout.TotalMilliseconds);
                return pipe;
            }
            catch (Exception ex) when (IsPipeFailure(ex))
            {
                pipe.Dispose();
                throw new CoordinatorLostException(ex);
            }
        }

        private static bool IsPipeFailure(Exception ex) =>
            ex is IOException && !(ex is CoordinatorLostException) || ex is ObjectDisposedException ||
            ex is TimeoutException || ex is InvalidOperationException && ex.Message.Contains("pipe", StringComparison.OrdinalIgnoreCase);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (_leaseLock)
            {
                this.CloseSnapshots();
                this.DropLeaseStream();
                _registry.Dispose();
                // Under the lease lock: no snapshot acquisition can read it afterwards.
                _page?.Dispose();
            }
            foreach (var session in _sessions.Values) session?.Dispose();
            _sessions.Dispose();
        }

        private sealed class Session : IDisposable
        {
            internal Session(Stream stream) => this.Stream = stream;
            internal Stream Stream { get; }
            internal bool Broken { get; private set; }

            public void Dispose()
            {
                this.Broken = true;
                this.Stream.Dispose();
            }
        }
    }
}
#endif
