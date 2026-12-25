#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;
using static LiteDB.Client.Coordinated.CoordinatorProtocol;

namespace LiteDB.Client.Coordinated
{
    /// <summary>The documents of a statement, which make calls of their own.</summary>
    internal interface IStatementDocuments
    {
        /// <summary>The statement failed: refuse the calls that the end of its documents makes.</summary>
        void Refuse();
    }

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

        internal long DirectReads;
        internal long IpcReads;
        internal long SnapshotOpens;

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
            // The answer still comes: the next request on this session would take it for its own.
            catch (ThreadInterruptedException) { session.Dispose(); throw; }
        }

        /// <summary>Send documents one at a time; see <c>CoordinatorHost.Pull</c>.</summary>
        internal int Stream(BsonDocument header, IEnumerable<BsonDocument> documents)
        {
            var e = documents.GetEnumerator();
            Exception failure = null;
            try { return this.Stream(header, e); }
            catch (Exception error) { failure = (error as CoordinatorLostException)?.Statement ?? error; throw; }
            finally
            {
                if (failure != null) (e as IStatementDocuments)?.Refuse();
                try { e.Dispose(); }
                catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.InputRelease, cleanup); }
            }
        }

        private int Stream(BsonDocument header, IEnumerator<BsonDocument> e)
        {
            var opening = Frame(header);
            var session = this.GetSession(null);
            var stream = session.Stream;
            Exception failure = null;
            // Until the last answer was read, the coordinator takes the next request for a part of this statement.
            var answered = false;
            session.Statements++;
            try
            {
                Write(stream, opening);
                BsonDocument previous = null;
                while (true)
                {
                    var message = Read(stream);
                    if (!message.ContainsKey("next"))
                    {
                        answered = true;
                        return Result(message).AsInt32;
                    }
                    if (previous != null && !message["id"].IsNull) previous["_id"] = message["id"];
                    byte[] next;
                    try
                    {
                        previous = null;
                        if (e.MoveNext()) previous = e.Current ?? throw new ArgumentNullException(nameof(e), "A document of the statement is null.");
                        // The documents went on after a call of theirs was cut off, and the pipe of this statement with it.
                        if (session.Broken) throw new LiteException(0, "A call made by the documents of this statement was cut off, which ended the statement.");
                        next = Frame(previous != null ? new BsonDocument { ["doc"] = previous } : new BsonDocument { ["end"] = true });
                    }
                    catch (Exception ex)
                    {
                        // Let the engine roll the operation back, then report the caller's error.
                        failure = ex;
                        // A call from the documents was cut off: the pipe is closed, and the statement ends with it.
                        if (session.Broken) break;
                        try
                        {
                            Write(stream, new BsonDocument { ["abort"] = ex.GetType().Name });
                            Read(stream);
                            answered = true;
                        }
                        // Not waited for: the coordinator rolls back when the pipe closes, too.
                        catch (ThreadInterruptedException interrupt)
                        {
                            session.Dispose();
                            ex.Attach(SecondaryFailure.StatementRollback, interrupt);
                        }
                        break;
                    }
                    Write(stream, next);
                }
            }
            catch (Exception ex) when (IsPipeFailure(ex))
            {
                throw new CoordinatorLostException(ex) { Statement = failure };
            }
            finally
            {
                session.Statements--;
                if (!answered) session.Dispose();
            }
            ExceptionDispatchInfo.Capture(failure).Throw();
            return 0;
        }

        /// <summary>Whether this thread is in the documents of a statement, so that its reads belong to that.</summary>
        internal bool InStatement => _sessions.Value is Session session && !session.Broken && session.Statements > 0;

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
            // The answer still comes: the next request on this session would take it for its own.
            catch (ThreadInterruptedException) { session.Dispose(); throw; }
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
            using (UninterruptedLock.Enter(_leaseLock))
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

            /// <summary>Statements that wait for the next document of this thread.</summary>
            internal int Statements { get; set; }

            public void Dispose()
            {
                this.Broken = true;
                this.Stream.Dispose();
            }
        }
    }
}
#endif
