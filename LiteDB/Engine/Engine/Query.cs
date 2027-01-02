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
        public IBsonDataReader Query(string collection, Query query)
        {
            this.ValidatePublicDispatch();
            if (string.IsNullOrWhiteSpace(collection)) throw new ArgumentNullException(nameof(collection));
            if (query == null) throw new ArgumentNullException(nameof(query));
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
                source);

            return exec.ExecuteQuery();
        }
    }
}
