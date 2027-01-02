using LiteDB.Utils.Extensions;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;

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
        private readonly IEnumerable<BsonDocument> _source;

        public QueryExecutor(
            LiteEngine engine,
            EngineState state,
            TransactionMonitor monitor,
            SortDisk sortDisk,
            DiskService disk,
            EnginePragmas pragmas,
            string collection,
            Query query,
            IEnumerable<BsonDocument> source)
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
            TransactionService transaction;
            bool isNew;

            try
            {
                transaction = _monitor.GetTransaction(true, true, out isNew);
            }
            catch (Exception ex)
            {
                _state.ThrowIfInterrupted(ex);
                throw;
            }

            transaction.AddCursor(_cursor);

            var enumerable = RunQuery();

            enumerable = enumerable.OnDispose(() => transaction.RemoveCursor(_cursor));

            if (isNew)
            {
                enumerable = enumerable.OnDispose(() => this.Release(transaction));
            }

            // return new BsonDataReader with IEnumerable source
            return new BsonDataReader(enumerable, _collection, _state, _query.SkipReadTransform);

            IEnumerable<BsonDocument> RunQuery()
            {
                // A transaction of its own has only this one collection to read.
                var snapshot = _query.InStateOf != null && !isNew && !_query.ForUpdate
                    ? transaction.CreateSnapshotInStateOf(_collection, _query.InStateOf)
                    : transaction.CreateSnapshot(_query.ForUpdate ? LockMode.Write : LockMode.Read, _collection, false);

                // no collection, no documents
                if (snapshot.CollectionPage == null && _source == null)
                {
                    // if query use Source (*) need runs with empty data source
                    if (_query.Select.UseSource)
                    {
                        // there is no group, so its key is null
                        var select = _query.GroupBy == null ? _query.Select : _query.Select.Bind(new BsonDocument(_query.Select.Parameters ?? new BsonDocument()));

                        if (_query.GroupBy != null) GroupByPipe.SetKeyParameter(select, BsonValue.Null);

                        yield return select.ExecuteScalar(_pragmas.Collation).AsDocument;
                    }

                    yield break;
                }

                // execute optimization before run query (will fill missing _query properties instance)
                var optimizer = new QueryOptimization(snapshot, _query, _source, _pragmas.Collation, _pragmas.IndexesOrdered, _pragmas.ComputedKeysCurrent, _pragmas.UtcDate, _pragmas.DateKeys);

                var queryPlan = optimizer.ProcessQuery();

                // if execution is just to get explan plan, return as single document result
                if (executionPlan)
                {
                    yield return this.ExplainPlan(queryPlan, snapshot);
                    yield break;
                }

                // get node list from query - distinct by dataBlock (avoid duplicate)
                // a query that did not ask for update still reads the write snapshot when this
                // transaction already has one; the snapshot chosen here is kept until the query ends
                queryPlan.Index.OnWriteSnapshot = snapshot.Mode == LockMode.Write;
                var nodes = queryPlan.Index.Run(snapshot.CollectionPage, new IndexService(snapshot, _pragmas.Collation, _disk.MAX_ITEMS_COUNT));

                // get current query pipe: normal or groupby pipe
                var pipe = queryPlan.GetPipe(transaction, snapshot, _sortDisk, _pragmas, _disk.MAX_ITEMS_COUNT);

                // only a write snapshot can change before this query ends
                var openRows = snapshot.Mode == LockMode.Write && _source == null ? new OpenRows(snapshot, transaction, queryPlan.IndexConditions, _pragmas.Collation) : null;

                if (openRows != null) nodes = ReadFailure.MarkAll(nodes);

                IEnumerable<BsonDocument> documents;

                if (openRows != null && queryPlan.IsComputed)
                {
                    documents = openRows.FollowComputed(pipe.Pipe(nodes, queryPlan));
                }
                else
                {
                    pipe.OpenRows = openRows;
                    documents = pipe.Pipe(nodes, queryPlan);
                }

                // start cursor elapsed timer which stops on dispose
                using var _ = _cursor.Elapsed.StartDisposable();

                using (var enumerator = documents.GetEnumerator())
                {
                    try
                    {
                        openRows?.Open();

                        var read = this.MoveNext(enumerator);

                        while (read)
                        {
                            _cursor.Fetched++;
                            _cursor.Elapsed.Stop();

                            yield return enumerator.Current;

                            if (transaction.State != TransactionState.Active) throw new LiteException(0, $"There is no more active transaction for this cursor: {_cursor.Query.ToSQL(_cursor.Collection)}");

                            _cursor.Elapsed.Start();

                            read = this.MoveNext(enumerator);
                        }
                    }
                    finally
                    {
                        // before the pipeline is disposed, which a change could still read from
                        openRows?.Close();
                    }
                }
            };
        }

        private void Release(TransactionService transaction)
        {
            try
            {
                _monitor.ReleaseTransaction(transaction);
            }
            catch (AggregateException ex)
            {
                // Closing the engine releases these pages too
                _state.ThrowIfInterrupted(ex);
                throw;
            }
        }

        private bool MoveNext(IEnumerator<BsonDocument> documents)
        {
            ExceptionDispatchInfo failure; // thrown after the catch block, see NestingGuard
            try
            {
                return documents.MoveNext();
            }
            catch (Exception ex)
            {
                failure = NestingGuard.Capture(ex);
                _state.Handle(ex, passesOn: true);
            }

            failure.Throw();
            return false;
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
            IEnumerable<BsonDocument> GetResultset()
            {
                using (var reader = this.ExecuteQuery(false))
                {
                    while (reader.Read())
                    {
                        yield return reader.Current.AsDocument;
                    }
                }
            }

            int result;

            // if collection starts with $ it's system collection
            if (into.StartsWith("$"))
            {
                SqlParser.ParseCollection(new Tokenizer(into), out var name, out var options);

                var sys = _engine.GetSystemCollection(name);

                result = sys.Output(GetResultset(), options);
            }
            // otherwise insert as normal collection
            else
            {
                result = _engine.Insert(into, GetResultset(), autoId);
            }

            return new BsonDataReader(result);
        }
    }
}
