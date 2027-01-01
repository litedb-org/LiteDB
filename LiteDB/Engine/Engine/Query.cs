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
            if (string.IsNullOrWhiteSpace(collection)) throw new ArgumentNullException(nameof(collection));
            if (query == null) throw new ArgumentNullException(nameof(query));
            _state.Validate();

            IEnumerable<BsonDocument> source = null;

            // test if is an system collection
            if (collection.StartsWith("$"))
            {
                SqlParser.ParseCollection(new Tokenizer(collection), out var name, out var options);

                // get registered system collection to get data source
                var sys = this.GetSystemCollection(name);

                source = sys.Input(options);

                // An external file is not part of this database. A nested query reports a caller's error itself,
                // which ends the record of it; a storage failure in there has stopped the engine.
                if (sys is SysFile || sys is SysQuery) source = _state.CallerFailures.Track(source);
                collection = sys.Name;
            }

            var exec = new QueryExecutor(
                this, 
                _state,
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
