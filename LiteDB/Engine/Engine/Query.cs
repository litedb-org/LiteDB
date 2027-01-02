using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        /// <summary>
        /// Run query over collection using a query definition. 
        /// Returns a new IBsonDataReader that run and return first document result (open transaction)
        /// </summary>
        public IBsonDataReader Query(string collection, Query query) => this.Query(collection, query, null);

        /// <summary>
        /// Run a query for a generated collection. When nothing in the query needs whole documents, the reader
        /// returns a <see cref="MappedRow"/> with <paramref name="mappedFields"/> for each of them.
        /// </summary>
        internal IBsonDataReader Query(string collection, Query query, MappedFields mappedFields)
        {
            this.ValidatePublicDispatch();
            if (string.IsNullOrWhiteSpace(collection)) throw new ArgumentNullException(nameof(collection));
            if (query == null) throw new ArgumentNullException(nameof(query));
            RequireParameters(query);
            _state.Validate();
            if (TransactionContext.For(this) != null &&
                ((collection.StartsWith("$") && collection != "$cols" && collection != "$indexes") || query.Into?.StartsWith("$") == true))
                throw new TransactionCapabilityException("Handle queries cannot access external input/output.");

            Func<TransactionService, IEnumerable<BsonDocument>> source = null;

            // test if is an system collection
            if (collection.StartsWith("$"))
            {
                SqlParser.ParseCollection(new Tokenizer(collection), out var name, out var options);

                // get registered system collection to get data source
                var sys = this.GetSystemCollection(name);

                source = transaction => sys.Input(options, transaction);

                // An external file is not part of this database. A nested query reports a caller's error itself,
                // which ends the record of it; a storage failure in there has stopped the engine.
                if (sys is SysFile || sys is SysQuery) source = transaction => _state.CallerFailures.Track(sys.Input(options, transaction));
                collection = sys.Name;
            }

            var state = System.Threading.Volatile.Read(ref _state); // before the services: see CopyHostServices
#if TESTING
            AfterStateRead?.Invoke();
#endif
            var exec = new QueryExecutor(
                this, 
                state,
                _monitor, 
                _sortDisk, 
                _disk,
                _header.Pragmas, 
                collection, 
                query, 
                source,
                mappedFields);

            return exec.ExecuteQuery();
        }

        /// <summary>
        /// Refuse parameters without a value before the query opens a transaction or reads its first document
        /// </summary>
        private static void RequireParameters(Query query)
        {
            var grouped = query.GroupBy != null;

            foreach (var include in query.Includes) BsonExpression.RequireParameters(include);
            foreach (var where in query.Where) BsonExpression.RequireParameters(where);
            foreach (var order in query.OrderBy) BsonExpression.RequireParameters(order.Expression, grouped);

            BsonExpression.RequireParameters(query.GroupBy);
            BsonExpression.RequireParameters(query.Having, grouped);
            BsonExpression.RequireParameters(query.Select, grouped);

            // a hand-built query can only name the vector, without values
            if (query.HasVectorFilter && query.VectorField.IndexOf('@') >= 0) BsonExpression.RequireParameters(ParseVectorField(query.VectorField));
        }

        private static BsonExpression ParseVectorField(string field)
        {
            try
            {
                return BsonExpression.Create(field);
            }
            catch (LiteException)
            {
                // no index can match this text, so the search ignores it
                return null;
            }
        }
    }
}
