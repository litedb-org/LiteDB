#if NET8_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Engine;
using LiteDB.Utils;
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

        /// <summary>The connection failed in a call that reported another error.</summary>
        internal volatile bool IsLost;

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
            if (session.Streaming > 0) session.HasNestedWrites = true;
            return Result(this.Receive(session, Frame(request)));
        }

        /// <summary>Send a frame, if there is one, and read the next message.</summary>
        private BsonDocument Receive(Session session, byte[] frame)
        {
            var received = false;
            try
            {
                if (frame != null) Write(session.Stream, frame);
                var message = Read(session.Stream);
                received = true;
                return message;
            }
            catch (Exception ex) when (IsPipeFailure(ex))
            {
                throw new CoordinatorLostException(ex);
            }
            catch (ThreadInterruptedException)
            {
                session.CutOff = true;
                throw;
            }
            finally
            {
                // Also when the thread was interrupted: the next call must not read this answer.
                if (!received) this.GiveUp(session);
            }
        }

        /// <summary>
        /// A new session would run the next call outside the transaction that this one takes along, so the
        /// whole client is lost. An interrupt ends only this session: the coordinator is healthy, and it rolls back
        /// what belongs to the session. The engine refuses the rest of the thread's transaction.
        /// </summary>
        private void GiveUp(Session session)
        {
            if (!session.CutOff) this.IsLost = true;
            session.Dispose();
        }

        /// <summary>
        /// Send documents one at a time; see <c>CoordinatorHost.Pull</c>. <paramref name="ended"/> runs when the
        /// operation is over and its source is still to be disposed.
        /// </summary>
        internal int Stream(BsonDocument header, IEnumerable<BsonDocument> documents, Action ended)
        {
            var opening = Frame(header);
            var session = this.GetSession(null);
            var stream = session.Stream;
            var answered = false;
            Exception callerError = null;
            Exception failure = null;
            IEnumerator<BsonDocument> source = null;
            session.Streaming++;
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
                    byte[] frame = null;
                    try
                    {
                        source ??= documents.GetEnumerator();
                        if (source.MoveNext())
                        {
                            previous = source.Current;
                            frame = Frame(new BsonDocument { ["doc"] = previous });
                        }
                        else
                        {
                            // Before the operation completes: as in direct mode, an error of it fails the operation.
                            var completed = source;
                            source = null;
                            completed.Dispose();
                        }
                    }
                    catch (Exception ex)
                    {
                        // Let the engine roll the operation back, then report the caller's error.
                        // It can be an I/O error too, which says nothing about the pipe.
                        callerError = ex;
                        try
                        {
                            Write(stream, new BsonDocument { ["abort"] = ex.GetType().FullName });
                            Read(stream);
                            answered = true;
                        }
                        // The coordinator is gone, or a nested call found that out: it rolls back as well.
                        // Not waited for after an interrupt: the coordinator rolls back when the pipe closes, too.
                        catch (Exception lost) when (IsPipeFailure(lost) || lost is ThreadInterruptedException)
                        {
                            if (lost is ThreadInterruptedException) session.CutOff = true;
                            ex.Attach(SecondaryFailure.StatementRollback, lost);
                        }
                        throw;
                    }
                    if (frame == null)
                    {
                        Write(stream, new BsonDocument { ["end"] = true });
                        var result = Read(stream);
                        answered = true;
                        return Result(result).AsInt32;
                    }
                    session.HasNestedWrites = true;
                    Write(stream, frame);
                }
            }
            catch (Exception ex) when ((failure = ex) != callerError && IsPipeFailure(ex))
            {
                throw failure = session.CutOff ? CallCutOff() : (Exception)new CoordinatorLostException(ex);
            }
            catch (ThreadInterruptedException ex) when (ex != callerError)
            {
                session.CutOff = true;
                throw;
            }
            finally
            {
                // The coordinator still waits for the source: the next call must not answer it.
                if (!answered) this.GiveUp(session);
                if (--session.Streaming == 0) session.HasNestedWrites = false;
                if (source != null)
                {
                    ended();
                    // The operation failed; its own error is the one to report.
                    try { source.Dispose(); }
                    catch (Exception cleanup) { failure?.Attach(SecondaryFailure.InputRelease, cleanup); }
                }
            }
        }

        internal IBsonDataReader QueryOverIpc(string collection, Query query)
        {
            Interlocked.Increment(ref IpcReads);
            var session = this.GetSession(null);
            if (session.Streaming > 0) session.HasNestedWrites = true;
            var rows = new List<BsonValue>();
            var frame = Frame(new BsonDocument { ["op"] = "query", ["c"] = collection, ["q"] = QueryToBson(query) });
            BsonDocument result;
            // Large results arrive as several frames; see CoordinatorProtocol.Chunk.
            do
            {
                result = Result(this.Receive(session, frame)).AsDocument;
                rows.AddRange(RowsOf(result));
                frame = null;
            } while (result["more"].AsBoolean);
            var reader = new BufferedDataReader(rows, result["c"].IsNull ? null : result["c"].AsString);
            // Of an INTO only the count arrives here, which is no document to transform.
            return _settings.ReadTransform == null || query.SkipReadTransform || query.Into != null
                ? reader
                : new TransformingDataReader(reader, _settings.ReadTransform);
        }

        /// <summary>An interrupt has ended the session of this thread.</summary>
        internal bool IsCutOff => Volatile.Read(ref _disposed) == 0 && this.ThreadSession()?.CutOff == true;

        /// <summary>The session of this thread, or null. Another thread that notices a lost coordinator disposes this client.</summary>
        private Session ThreadSession()
        {
            try { return _sessions.Value; }
            catch (ObjectDisposedException ex) { throw new CoordinatorLostException(ex); }
        }

        private Session GetSession(TimeSpan? connectTimeout)
        {
            if (this.IsLost) throw new CoordinatorLostException(null);
            var session = this.ThreadSession();
            if (session != null && !session.Broken) return session;
            // A new session would run a nested call outside the operation it belongs to.
            if (session?.Streaming > 0) throw session.CutOff ? CallCutOff() : (Exception)new CoordinatorLostException(null);
            session?.Dispose();
            session = new Session(this.OpenPipe(connectTimeout ?? TimeSpan.FromSeconds(5)));
            try { _sessions.Value = session; }
            catch (ObjectDisposedException ex)
            {
                session.Dispose();
                throw new CoordinatorLostException(ex);
            }
            // Dispose marks the client before it closes the sessions that it finds. This one can be too late for
            // it, and it replaced a session whose transaction is gone: the call would be stored by itself.
            Interlocked.MemoryBarrier();
            if (Volatile.Read(ref _disposed) != 0)
            {
                session.Dispose();
                throw new CoordinatorLostException(null);
            }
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

        private static LiteException CallCutOff() => new LiteException(0,
            "An interrupt cut off a call of this operation's document source. The operation was rolled back, so the source can no longer use the database.");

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

#if DEBUG || TESTING
        internal IDisposable SessionForTests => _sessions.Value;
#endif

        private sealed class Session : IDisposable
        {
            internal Session(Stream stream) => this.Stream = stream;
            internal Stream Stream { get; }
            internal bool Broken { get; private set; }

            /// <summary>An interrupt ended a call before its answer. Only this thread's work is lost with the session.</summary>
            internal bool CutOff { get; set; }

            /// <summary>Operations on this thread that are streaming the documents of a caller's enumerator.</summary>
            internal int Streaming { get; set; }

            /// <summary>
            /// The streaming operation may have written something that only the coordinator sees: it has
            /// received a document, or a call of the enumerator went to the coordinator.
            /// </summary>
            internal bool HasNestedWrites { get; set; }

            public void Dispose()
            {
                this.Broken = true;
                this.Stream.Dispose();
            }
        }
    }
}
#endif
