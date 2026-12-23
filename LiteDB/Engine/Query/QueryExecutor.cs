using System;
using System.Collections.Generic;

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
            IEnumerable<BsonDocument> source,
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
            var transaction = _monitor.GetTransaction(true, true, out var isNew);

            transaction.AddCursor(_cursor);

            // return new BsonDataReader with IEnumerable source
            return new BsonDataReader(this.RunQuery(transaction, isNew, executionPlan), _collection, _state);
        }

        /// <summary>
        /// Plan and run the query. The cursor (and a transaction created for it) is released when the enumerator ends or is disposed
        /// </summary>
        private IEnumerable<BsonDocument> RunQuery(TransactionService transaction, bool isNew, bool executionPlan)
        {
            try
            {
                var snapshot = transaction.CreateSnapshot(_query.ForUpdate ? LockMode.Write : LockMode.Read, _collection, false);

                // Standalone FOR UPDATE queries release rather than commit their
                // transaction. Cover its pending view before exposing any result.
                if (_query.ForUpdate && transaction.QueryOnly)
                    _disk.CompleteCommitTicket(transaction.Pages.CommitTicket);

                // no collection, no documents
                if (snapshot.CollectionPage == null && _source == null)
                {
                    // if query use Source (*) need runs with empty data source
                    if (_query.Select.UseSource)
                    {
                        yield return _query.Select.ExecuteScalar(_pragmas.Collation).AsDocument;
                    }

                    yield break;
                }

                // execute optimization before run query (will fill missing _query properties instance)
                var optimizer = new QueryOptimization(snapshot, _query, _source, _pragmas.Collation, _pragmas.IndexesOrdered);

                var queryPlan = optimizer.ProcessQuery();
                queryPlan.MappedFields = _mappedFields;

                // if execution is just to get explan plan, return as single document result
                if (executionPlan)
                {
                    yield return this.ExplainPlan(queryPlan, snapshot);
                    yield break;
                }

                // get node list from query - distinct by dataBlock (avoid duplicate)
                queryPlan.Index.ForUpdate = _query.ForUpdate;
                var nodes = queryPlan.Index.Run(snapshot.CollectionPage, new IndexService(snapshot, _pragmas.Collation, _disk.MAX_ITEMS_COUNT));

                // get current query pipe: normal or groupby pipe
                var pipe = queryPlan.GetPipe(transaction, snapshot, _sortDisk, _pragmas, _disk.MAX_ITEMS_COUNT);

                // start cursor elapsed timer which stops on dispose
                _cursor.Elapsed.Start();

                try
                {
                    using (var enumerator = pipe.Pipe(nodes, queryPlan).GetEnumerator())
                    {
                        while (this.MoveNext(enumerator))
                        {
                            _cursor.Fetched++;
                            _cursor.Elapsed.Stop();

                            yield return enumerator.Current;

                            if (transaction.State != TransactionState.Active) throw new LiteException(0, $"There is no more active transaction for this cursor: {_cursor.Query.ToSQL(_cursor.Collection)}");

                            _cursor.Elapsed.Start();
                        }
                    }
                }
                finally
                {
                    _cursor.Elapsed.Stop();
                }
            }
            finally
            {
                // a failure to remove the cursor must not keep the transaction
                try
                {
                    transaction.RemoveCursor(_cursor);
                }
                finally
                {
                    if (isNew) _monitor.ReleaseTransaction(transaction);
                }
            }
        }

        private bool MoveNext(IEnumerator<BsonDocument> enumerator)
        {
            try
            {
                return enumerator.MoveNext();
            }
            catch (Exception ex)
            {
                _state.Handle(ex);
                throw;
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
                using var dispatch = TransactionContext.Dispatch(_engine);
                result = _engine.Insert(into, GetResultset(), autoId);
            }

            return new BsonDataReader(result);
        }
    }
}
