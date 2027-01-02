using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using LiteDB.Utils;

using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Class that execute QueryPlan returing results
    /// </summary>
    internal class QueryExecutor
    {
        private readonly LiteEngine _engine;
        private readonly EngineState _state;
        private readonly TransactionMonitor _monitor;
        private readonly SortDisk _sortDisk;
        private readonly DiskService _disk;
        private readonly EnginePragmas _pragmas;
        private readonly CursorInfo _cursor;
        private readonly string _collection;
        private readonly Query _query;
        private readonly Func<TransactionService, IEnumerable<BsonDocument>> _source;
        private readonly MappedFields _mappedFields;

        public QueryExecutor(
            LiteEngine engine,
            EngineState state,
            TransactionMonitor monitor,
            SortDisk sortDisk,
            DiskService disk,
            EnginePragmas pragmas,
            string collection,
            Query query,
            Func<TransactionService, IEnumerable<BsonDocument>> source,
            MappedFields mappedFields = null)
        {
            _engine = engine;
            _state = state;
            _monitor = monitor;
            _sortDisk = sortDisk;
            _disk = disk;
            _pragmas = pragmas;
            _collection = collection;
            _query = query;

            _cursor = new CursorInfo(collection, query);

            LOG(_query.ToSQL(_collection).Replace(Environment.NewLine, " "), "QUERY");

            // source will be != null when query will run over external data source, like system collections or files (not user collection)
            _source = source;

            // only the caller of this query maps rows; a target collection and a read transform need documents
            _mappedFields = source == null && query.Into == null && !state.TransformsReads ? mappedFields : null;
        }

        public BsonDataReader ExecuteQuery()
        {
            if (_query.Into == null)
            {
                return this.ExecuteQuery(_query.ExplainPlan);
            }
            else
            {
                return this.ExecuteQueryInto(_query.Into, _query.IntoAutoId);
            }
        }

        /// <summary>
        /// Run query definition into engine. Execute optimization to get query planner
        /// </summary>
        internal BsonDataReader ExecuteQuery(bool executionPlan)
        {
            // get current transaction (if contains a explicit transaction) or a query-only transaction
            TransactionService transaction = null;
            Exception failure = null;
            ExceptionDispatchInfo thrown; // thrown after the catch block, see NestingGuard

            try
            {
                transaction = _monitor.EnterTransaction(true, true, out var isNew);
                if (_state.Disposed)
                {
                    // As in LiteEngine.EnterTransaction: the monitor can be the one of a reopened engine.
                    if (isNew) _monitor.Discard(transaction);
                    throw _state.Failure ?? LiteException.EngineDisposed();
                }
                transaction.AddCursor(_cursor);

                // return new BsonDataReader with IEnumerable source; this reads the first document
                return new BsonDataReader(this.RunQuery(transaction, isNew, executionPlan), _collection, _state, _query.SkipReadTransform);
            }
            catch (Exception ex)
            {
                failure = _state.ClosedCallError(ex) ?? ex;
                thrown = ExceptionDispatchInfo.Capture(failure);
            }
            finally
            {
                transaction?.ExitCall(failure);
            }

            thrown.Throw();
            return null;
        }

        /// <summary>
        /// Plan and run the query. The cursor (and a transaction created for it) is released when the enumerator ends or is disposed
        /// </summary>
        private IEnumerable<BsonDocument> RunQuery(TransactionService transaction, bool isNew, bool executionPlan)
        {
            // the call that opens the reader covers everything up to the first document
            var call = new CursorCall();

            try
            {
                var enumerator = this.Open(transaction, isNew, executionPlan, out var single, out var hasSingle)?.GetEnumerator();

                if (enumerator == null)
                {
                    if (!hasSingle) yield break;
                    call.Pause(transaction);
                    yield return single;
                    yield break;
                }

                try
                {
                    _openRows?.Open();

                    var read = this.MoveNext(enumerator);

                    while (read)
                    {
                        _cursor.Fetched++;
                        _cursor.Elapsed.Stop();

                        // the caller has the document: until it asks for the next one, a Dispose of
                        // the engine on another thread may end the transaction
                        var current = enumerator.Current;
                        call.Pause(transaction);
                        yield return current;

                        if (!call.Resume(transaction)) throw _failure = LiteException.CallCutOff();
                        if (transaction.State != TransactionState.Active) throw _failure = new LiteException(0, $"There is no more active transaction for this cursor: {_cursor.Query.ToSQL(_cursor.Collection)}");

                        _cursor.Elapsed.Start();

                        read = this.MoveNext(enumerator);
                    }
                }
                finally
                {
                    try
                    {
                        // Also when the caller disposes the reader between two documents: the pipeline gives
                        // back its pages. It reads none any more, so this works in a closed engine too.
                        call.Resume(transaction);

                        // before the pipeline is disposed, which a change could still read from
                        try { _openRows?.Close(); }
                        finally { enumerator.Dispose(); }
                    }
                    catch (Exception cleanup) when (_failure != null) { this.AttachRelease(cleanup); }
                    finally
                    {
                        _cursor.Elapsed.Stop();
                    }
                }
            }
            finally
            {
                // A transaction that was cut off between two documents is no longer this reader's.
                var entered = call.Resume(transaction);
                try
                {
                    transaction.RemoveCursor(_cursor);
                }
                finally
                {
                    try
                    {
                        if (entered && isNew) _monitor.ReleaseTransaction(transaction);
                    }
                    catch (Exception cleanup) when (_failure != null) { this.AttachRelease(cleanup); }
                    finally
                    {
                        call.Pause(transaction, _failure);
                    }
                }
            }
        }

        /// <summary>
        /// Take the snapshot and plan the query. Returns its documents, or null when there are none or only the
        /// one in <paramref name="single"/>.
        /// </summary>
        private IEnumerable<BsonDocument> Open(TransactionService transaction, bool isNew, bool executionPlan, out BsonDocument single, out bool hasSingle)
        {
            single = null;
            hasSingle = false;
            try
            {
                // Nothing can be written here, so there is no writer to keep out either. A write snapshot would
                // make Commit write a commit record to the log of a file that is open for reading only.
                var forUpdate = _query.ForUpdate && !_disk.IsReadOnly;

                // A transaction of its own has only this one collection to read.
                var snapshot = _query.InStateOf != null && !isNew && !_query.ForUpdate
                    ? transaction.CreateSnapshotInStateOf(_collection, _query.InStateOf)
                    : transaction.CreateSnapshot(forUpdate ? LockMode.Write : LockMode.Read, _collection, false);

                // Standalone FOR UPDATE queries release rather than commit their
                // transaction. Cover its pending view before exposing any result.
                if (forUpdate && transaction.QueryOnly)
                    _disk.CompleteCommitTicket(transaction.Pages.CommitTicket);

                // no collection, no documents
                if (snapshot.CollectionPage == null && _source == null)
                {
                    // if query use Source (*) need runs with empty data source
                    hasSingle = _query.Select.UseSource;
                    if (!hasSingle) return null;

                    // there is no group, so its key is null
                    var select = _query.GroupBy == null ? _query.Select : _query.Select.Bind(new BsonDocument(_query.Select.Parameters ?? new BsonDocument()));

                    if (_query.GroupBy != null) GroupByPipe.SetKeyParameter(select, BsonValue.Null);

                    single = select.ExecuteScalar(_pragmas.Collation).AsDocument;
                    return null;
                }

                // execute optimization before run query (will fill missing _query properties instance)
                var optimizer = new QueryOptimization(snapshot, _query, _source?.Invoke(transaction), _pragmas.Collation, _pragmas.IndexesOrdered, _pragmas.ComputedKeysCurrent, _pragmas.UtcDate, _pragmas.DateKeys);

                var queryPlan = optimizer.ProcessQuery();
                queryPlan.MappedFields = _mappedFields;

                // if execution is just to get explan plan, return as single document result
                if (executionPlan)
                {
                    single = this.ExplainPlan(queryPlan, snapshot);
                    hasSingle = true;
                    return null;
                }

                // get node list from query - distinct by dataBlock (avoid duplicate)
                // a query that did not ask for update still reads the write snapshot when this
                // transaction already has one; the snapshot chosen here is kept until the query ends
                queryPlan.Index.OnWriteSnapshot = snapshot.Mode == LockMode.Write;
                var nodes = queryPlan.Index.Run(snapshot.CollectionPage, new IndexService(snapshot, _pragmas.Collation, _disk.MAX_ITEMS_COUNT));

                // get current query pipe: normal or groupby pipe
                var pipe = queryPlan.GetPipe(transaction, snapshot, _sortDisk, _pragmas, _disk.MAX_ITEMS_COUNT);

                // only a write snapshot can change before this query ends
                _openRows = snapshot.Mode == LockMode.Write && _source == null ? new OpenRows(snapshot, transaction, queryPlan.IndexConditions, _pragmas.Collation) : null;

                if (_openRows != null) nodes = ReadFailure.MarkAll(nodes);

                // start cursor elapsed timer which stops on dispose
                _cursor.Elapsed.Start();

                if (_openRows != null && queryPlan.IsComputed) return _openRows.FollowComputed(pipe.Pipe(nodes, queryPlan));

                pipe.OpenRows = _openRows;
                return pipe.Pipe(nodes, queryPlan);
            }
            // A filter: a rethrow needs more stack, see NestingGuard.
            catch (Exception ex) when ((_failure = ex) == null) { throw; }
        }

        /// <summary>The rows that this query still has to read while its own transaction changes them, or null.</summary>
        private OpenRows _openRows;

        /// <summary>The failure that ended the query: what its release fails with is attached to it (#2803).</summary>
        private Exception _failure;

        /// <summary>The reader sees only the failure of the query: a file that turned out damaged stops the engine here.</summary>
        private void AttachRelease(Exception cleanup)
        {
            // The first error comes first here, too: later calls name what stopped the engine.
            _state.Handle(_failure, passesOn: true);
            _state.Handle(cleanup, passesOn: true);
            _failure.Attach(SecondaryFailure.QueryRelease, cleanup);
        }

        private bool MoveNext(IEnumerator<BsonDocument> enumerator)
        {
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                return enumerator.MoveNext();
            }
            catch (Exception ex)
            {
                failure = NestingGuard.Capture(ex);
                _state.Handle(ex, passesOn: true);
                if (_state.CutOffError(ex) is Exception cutOff) failure = ExceptionDispatchInfo.Capture(cutOff);
                _failure = failure.SourceException;
            }

            failure.Throw();
            return false;
        }

        /// <summary>
        /// The call in which a reader's pipeline runs: the one that opens the reader up to the first
        /// document, then one for each further document and one to release the reader.
        /// </summary>
        private struct CursorCall
        {
            private enum Phase : byte { Opening, Paused, Entered }

            private Phase _phase;

            /// <summary>The call ends, with <paramref name="failure"/> when reading failed.</summary>
            public void Pause(TransactionService transaction, Exception failure = null)
            {
                var entered = _phase == Phase.Entered;
                _phase = Phase.Paused;
                if (entered) transaction.ExitCall(failure);
            }

            /// <summary>
            /// False when the transaction was cut off meanwhile.
            /// </summary>
            public bool Resume(TransactionService transaction)
            {
                if (_phase == Phase.Paused && transaction.TryEnterCall()) _phase = Phase.Entered;
                return _phase != Phase.Paused;
            }
        }

        /// <summary>
        /// Execution plan plus the diagnostics that read the index - only an explained query pays for them
        /// </summary>
        private BsonDocument ExplainPlan(QueryPlan queryPlan, Snapshot snapshot)
        {
            var plan = queryPlan.GetExecutionPlan();
            var indexer = new IndexService(snapshot, _pragmas.Collation, _disk.MAX_ITEMS_COUNT);
            var warning = IndexKeyTypeWarning.Find(queryPlan.Index, snapshot.CollectionPage, indexer);

            if (warning != null)
            {
                plan["index"]["warning"] = warning;
            }

            return plan;
        }

        /// <summary>
        /// Execute query and insert result into another collection. Support external collections
        /// </summary>
        internal BsonDataReader ExecuteQueryInto(string into, BsonAutoId autoId)
        {
            IEnumerable<BsonDocument> GetResultset(bool export)
            {
                var reader = this.ExecuteQuery(false);
                try
                {
                    while (reader.Read())
                    {
                        yield return reader.Current.AsDocument;
                    }
                }
                finally
                {
                    try { reader.Dispose(); }
                    catch (Exception cleanup) when (export)
                    {
                        // After a failed write of the file this is only attached: a damaged file stops the engine here.
                        // Insert does that itself, after the error that ended it.
                        _state.Handle(cleanup);
                        throw;
                    }
                }
            }

            int result;

            // if collection starts with $ it's system collection
            if (into.StartsWith("$"))
            {
                SqlParser.ParseCollection(new Tokenizer(into), out var name, out var options);

                var sys = _engine.GetSystemCollection(name);

                result = sys.Output(GetResultset(export: true), options);
            }
            // otherwise insert as normal collection
            else
            {
                using var dispatch = TransactionContext.Dispatch(_engine);
                result = _engine.Insert(into, GetResultset(export: false), autoId);
            }

            return new BsonDataReader(result);
        }
    }
}
