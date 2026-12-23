using LiteDB.Engine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace LiteDB
{
    /// <summary>
    /// An IQueryable-like class to write fluent query in documents in collection.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode(AotCompatibility.RuntimeModelMapping)]
    [System.Diagnostics.CodeAnalysis.RequiresDynamicCode(AotCompatibility.RuntimeTypeConstruction)]
    public partial class LiteQueryable<T> : ILiteQueryable<T>
    {
        private readonly LiteDatabaseContext _context;
        protected readonly string _collection;
        protected readonly Query _query;
        private readonly Func<BsonDocument, T> _deserialize;
        private readonly bool _useGeneratedMappers;
        private readonly MappedFields _mappedFields; // null unless _deserialize accepts mapped rows

        protected ILiteEngine _engine => _context.Engine;

        protected BsonMapper _mapper => _context.Mapper;

        internal LiteDatabaseContext Context => _context;

        // indicate that T type are simple and result are inside first document fields (query always return a BsonDocument)
        private readonly bool _isSimpleType = Reflection.IsSimpleType(typeof(T));

        internal LiteQueryable(LiteDatabaseContext context, string collection, Query query)
            : this(context, collection, query, null)
        {
        }

        internal LiteQueryable(LiteDatabaseContext context, string collection, Query query, Func<BsonDocument, T> deserialize)
            : this(context, collection, query, deserialize, false)
        {
        }

        internal LiteQueryable(LiteDatabaseContext context, string collection, Query query, Func<BsonDocument, T> deserialize, bool useGeneratedMappers, MappedFields mappedFields = null)
        {
            _context = context;
            _collection = collection;
            _query = query;
            _deserialize = deserialize;
            _useGeneratedMappers = useGeneratedMappers;
            _mappedFields = mappedFields;
        }

        /// <summary>
        /// A query created by a generated collection must always carry its statically registered deserializer.
        /// Failing here keeps a missing one from silently degrading into runtime model mapping.
        /// </summary>
        private void EnsureRuntimeMappingAllowed()
        {
            if (_useGeneratedMappers)
            {
                throw new InvalidOperationException($"A source-generated query over '{typeof(T).FullName}' has no generated deserializer and must not fall back to runtime model mapping.");
            }
        }

        private BsonExpression GetExpression<K>(Expression<Func<T, K>> expression) =>
            _useGeneratedMappers ? _mapper.GetGeneratedExpression(expression) : _mapper.GetExpression(expression);

        #region Includes

        /// <summary>
        /// Load cross reference documents from path expression (DbRef reference)
        /// </summary>
        public ILiteQueryable<T> Include<K>(Expression<Func<T, K>> path)
        {
            if (_useGeneratedMappers) throw new NotSupportedException("Generated query includes require generated DbRef serialization and hydration support.");
            _query.Includes.Add(this.GetExpression(path));
            return this;
        }

        /// <summary>
        /// Load cross reference documents from path expression (DbRef reference)
        /// </summary>
        public ILiteQueryable<T> Include(BsonExpression path)
        {
            if (_useGeneratedMappers) throw new NotSupportedException("Generated query includes require generated DbRef serialization and hydration support.");
            _query.Includes.Add(path);
            return this;
        }

        /// <summary>
        /// Load cross reference documents from path expression (DbRef reference)
        /// </summary>
        public ILiteQueryable<T> Include(List<BsonExpression> paths)
        {
            if (_useGeneratedMappers) throw new NotSupportedException("Generated query includes require generated DbRef serialization and hydration support.");
            _query.Includes.AddRange(paths);
            return this;
        }

        #endregion

        #region Where

        /// <summary>
        /// Filters a sequence of documents based on a predicate expression
        /// </summary>
        public ILiteQueryable<T> Where(BsonExpression predicate)
        {
            _query.Where.Add(predicate);
            return this;
        }

        /// <summary>
        /// Filters a sequence of documents based on a predicate expression
        /// </summary>
        public ILiteQueryable<T> Where(string predicate, BsonDocument parameters)
        {
            _query.Where.Add(BsonExpression.Create(predicate, parameters));
            return this;
        }

        /// <summary>
        /// Filters a sequence of documents based on a predicate expression
        /// </summary>
        public ILiteQueryable<T> Where(string predicate, params BsonValue[] args)
        {
            _query.Where.Add(BsonExpression.Create(predicate, args));
            return this;
        }

        /// <summary>
        /// Filters a sequence of documents based on a predicate expression
        /// </summary>
        public ILiteQueryable<T> Where(Expression<Func<T, bool>> predicate)
        {
            return this.Where(this.GetExpression(predicate));
        }

        #endregion

        #region OrderBy

        /// <summary>
        /// Sort the documents of resultset in ascending (or descending) order according to a key.
        /// </summary>
        public ILiteQueryable<T> OrderBy(BsonExpression keySelector, int order = Query.Ascending)
        {
            if (_query.OrderBy.Count > 0) throw new ArgumentException("Multiple OrderBy calls are not supported. Use ThenBy for additional sort keys.");

            _query.OrderBy.Add(new QueryOrder(keySelector, order));
            return this;
        }

        /// <summary>
        /// Sort the documents of resultset in ascending (or descending) order according to a key (support only one OrderBy)
        /// </summary>
        public ILiteQueryable<T> OrderBy<K>(Expression<Func<T, K>> keySelector, int order = Query.Ascending)
        {
            return this.OrderBy(this.GetExpression(keySelector), order);
        }

        /// <summary>
        /// Sort the documents of resultset in descending order according to a key.
        /// </summary>
        public ILiteQueryable<T> OrderByDescending(BsonExpression keySelector) => this.OrderBy(keySelector, Query.Descending);

        /// <summary>
        /// Sort the documents of resultset in descending order according to a key.
        /// </summary>
        public ILiteQueryable<T> OrderByDescending<K>(Expression<Func<T, K>> keySelector) => this.OrderBy(keySelector, Query.Descending);

        /// <summary>
        /// Appends an ascending sort expression that is applied when previous keys are equal.
        /// </summary>
        public ILiteQueryable<T> ThenBy(BsonExpression keySelector)
        {
            if (_query.OrderBy.Count == 0) return this.OrderBy(keySelector, Query.Ascending);

            _query.OrderBy.Add(new QueryOrder(keySelector, Query.Ascending));
            return this;
        }

        /// <summary>
        /// Appends an ascending sort expression that is applied when previous keys are equal.
        /// </summary>
        public ILiteQueryable<T> ThenBy<K>(Expression<Func<T, K>> keySelector)
        {
            return this.ThenBy(this.GetExpression(keySelector));
        }

        /// <summary>
        /// Appends a descending sort expression that is applied when previous keys are equal.
        /// </summary>
        public ILiteQueryable<T> ThenByDescending(BsonExpression keySelector)
        {
            if (_query.OrderBy.Count == 0) return this.OrderBy(keySelector, Query.Descending);

            _query.OrderBy.Add(new QueryOrder(keySelector, Query.Descending));
            return this;
        }

        /// <summary>
        /// Appends a descending sort expression that is applied when previous keys are equal.
        /// </summary>
        public ILiteQueryable<T> ThenByDescending<K>(Expression<Func<T, K>> keySelector)
        {
            return this.ThenByDescending(this.GetExpression(keySelector));
        }

        #endregion

        #region GroupBy

        /// <summary>
        /// Groups the documents of resultset according to a specified key selector expression (support only one GroupBy)
        /// </summary>
        public ILiteQueryable<IGrouping<K, T>> GroupBy<K>(Expression<Func<T, K>> keySelector)
        {
            var expression = this.GetExpression(keySelector);

            this.GroupBy(expression);

            if (_useGeneratedMappers)
            {
                var deserializeKey = this.CreateGeneratedGroupingKeyDeserializer<K>();

                IGrouping<K, T> DeserializeGrouping(BsonDocument document)
                {
                    var key = deserializeKey(document[LiteGroupingFieldNames.Key]);
                    var items = document[LiteGroupingFieldNames.Items].AsArray
                        .Select(item => _deserialize(item.AsDocument))
                        .ToList();
                    return new LiteGrouping<K, T>(key, items);
                }

                return new LiteQueryable<IGrouping<K, T>>(
                    _context,
                    _collection,
                    _query,
                    DeserializeGrouping,
                    true);
            }

            _mapper.RegisterGroupingType<K, T>();
            return new LiteQueryable<IGrouping<K, T>>(_context, _collection, _query);
        }

        /// <summary>
        /// Groups the documents of resultset according to a specified key selector expression (support only one GroupBy)
        /// </summary>
        public ILiteQueryable<T> GroupBy(BsonExpression keySelector)
        {
            if (_query.GroupBy != null) throw new ArgumentException("GROUP BY already defined in this query");

            _query.GroupBy = keySelector;
            return this;
        }

        #endregion

        #region Having

        /// <summary>
        /// Filter documents after group by pipe according to predicate expression (requires GroupBy and support only one Having)
        /// </summary>
        public ILiteQueryable<T> Having(BsonExpression predicate)
        {
            if (_query.Having != null) throw new ArgumentException("HAVING already defined in this query");

            _query.Having = predicate;
            return this;
        }

        #endregion

        #region Select

        /// <summary>
        /// Transform input document into a new output document. Can be used with each document, group by or all source
        /// </summary>
        public ILiteQueryable<BsonDocument> Select(BsonExpression selector)
        {
            _query.Select = selector;

            return new LiteQueryable<BsonDocument>(_context, _collection, _query, document => document, _useGeneratedMappers);
        }

        /// <summary>
        /// Project each document of resultset into a new document/value based on selector expression
        /// </summary>
        public ILiteQueryable<K> Select<K>(Expression<Func<T, K>> selector)
        {
            _query.Select = this.GetExpression(selector);

            Func<BsonDocument, K> deserialize = null;
            if (_useGeneratedMappers)
            {
                if (_mapper.TryGetGeneratedExecutionMap<K>(out var map))
                {
                    var options = _mapper.ValidateGeneratedExecutionConfiguration(map);
                    deserialize = document => map.Deserialize(document, options);
                }
                else if (GeneratedScalarConverter.CanConvert(typeof(K)))
                {
                    deserialize = document => GeneratedScalarConverter.Convert<K>(document[document.Keys.First()]);
                }
                else
                {
                    throw new NotSupportedException($"Projection type '{typeof(K).FullName}' requires a registered generated execution map.");
                }
            }

            return new LiteQueryable<K>(_context, _collection, _query, deserialize, _useGeneratedMappers);
        }

        #endregion

        #region Offset/Limit/ForUpdate

        /// <summary>
        /// Execute query locking collection in write mode. This is avoid any other thread change results after read document and before transaction ends
        /// </summary>
        public ILiteQueryableResult<T> ForUpdate()
        {
            _query.ForUpdate = true;
            return this;
        }

        /// <summary>
        /// Bypasses a specified number of documents in resultset and retun the remaining documents (same as Skip)
        /// </summary>
        public ILiteQueryableResult<T> Offset(int offset)
        {
            _query.Offset = offset;
            return this;
        }

        /// <summary>
        /// Bypasses a specified number of documents in resultset and retun the remaining documents (same as Offset)
        /// </summary>
        public ILiteQueryableResult<T> Skip(int offset) => this.Offset(offset);

        /// <summary>
        /// Return a specified number of contiguous documents from start of resultset
        /// </summary>
        public ILiteQueryableResult<T> Limit(int limit)
        {
            _query.Limit = limit;
            return this;
        }

        #endregion

        #region Execute Result

        /// <summary>
        /// Execute query and returns resultset as generic BsonDataReader
        /// </summary>
        public IBsonDataReader ExecuteReader() => this.ExecuteReader(null);

        private IBsonDataReader ExecuteReader(MappedFields mappedFields)
        {
            _query.ExplainPlan = false;

            return UnboundEngine.Query(_engine, _collection, _query, mappedFields);
        }

        /// <summary>
        /// Execute query and return resultset as IEnumerable of documents
        /// </summary>
        public IEnumerable<BsonDocument> ToDocuments()
        {
            // The projection marker is for typed materialization only. A document handed to the
            // caller must map like any other document (BsonMapper.ToObject is public).
            foreach (var doc in this.ReadDocuments())
            {
                doc.IsProjectionValue = false;

                yield return doc;
            }
        }

        private IEnumerable<BsonDocument> ReadDocuments()
        {
            using (var reader = this.ExecuteReader())
            {
                while (reader.Read())
                {
                    yield return reader.Current as BsonDocument;
                }
            }
        }

        // What a generated map creates its entities from: mapped rows or documents
        private IEnumerable<BsonDocument> ReadGeneratedRows()
        {
            using (var reader = this.ExecuteReader(_mappedFields))
            {
                while (reader.Read())
                {
                    var row = reader.Current as BsonDocument;
                    row.IsProjectionValue = false;

                    yield return row;
                }
            }
        }

        /// <summary>
        /// Execute query and return resultset as IEnumerable of T. If T is a ValueType or String, return values only (not documents)
        /// </summary>
        public IEnumerable<T> ToEnumerable()
        {
            if (_deserialize != null)
            {
                return this.ReadGeneratedRows().Select(_deserialize);
            }

            this.EnsureRuntimeMappingAllowed();

            if (_isSimpleType)
            {
                return this.ToDocuments()
                    .Select(x => x[x.Keys.First()])
                    .Select(x => (T)_mapper.Deserialize(typeof(T), x));
            }
            else if (typeof(T) == typeof(BsonDocument))
            {
                // Raw reads still need deserialization callbacks; ToObject returns documents unchanged.
                return this.ToDocuments()
                    .Select(x => (T)_mapper.Deserialize(typeof(T), x));
            }
            else
            {
                return this.ReadDocuments()
                    .Select(x => _mapper.ToObject<T>(x));
            }
        }

        /// <summary>
        /// Execute query and return results as a List
        /// </summary>
        public List<T> ToList()
        {
            return this.ToEnumerable().ToList();
        }

        /// <summary>
        /// Execute query and return results as an Array
        /// </summary>
        public T[] ToArray()
        {
            return this.ToEnumerable().ToArray();
        }

        /// <summary>
        /// Get execution plan over current query definition to see how engine will execute query
        /// </summary>
        public BsonDocument GetPlan()
        {
            _query.ExplainPlan = true;

            var reader = _engine.Query(_collection, _query);

            return reader.ToEnumerable().FirstOrDefault()?.AsDocument;
        }

        #endregion

        #region Execute Single/First

        /// <summary>
        /// Returns the only document of resultset, and throw an exception if there not exactly one document in the sequence
        /// </summary>
        public T Single()
        {
            return this.ToEnumerable().Single();
        }

        /// <summary>
        /// Returns the only document of resultset, or null if resultset are empty; this method throw an exception if there not exactly one document in the sequence
        /// </summary>
        public T SingleOrDefault()
        {
            return this.ToEnumerable().SingleOrDefault();
        }

        /// <summary>
        /// Returns first document of resultset
        /// </summary>
        public T First()
        {
            return this.ToEnumerable().First();
        }

        /// <summary>
        /// Returns first document of resultset or null if resultset are empty
        /// </summary>
        public T FirstOrDefault()
        {
            return this.ToEnumerable().FirstOrDefault();
        }

        #endregion

        #region Execute Count

        /// <summary>
        /// Execute Count methos in filter query
        /// </summary>
        public int Count()
        {
            var oldSelect = _query.Select;

            try
            {
                _query.Select = QueryAggregateExpressions.Count.Bind(new BsonDocument());
                var count = this.ToDocuments().Single()["count"].AsInt64;

                if (count > int.MaxValue) throw new OverflowException($"The query matches {count} documents, which does not fit an Int32. Use LongCount().");

                return (int)count;
            }
            finally
            {
                _query.Select = oldSelect;
            }
        }

        /// <summary>
        /// Execute Count methos in filter query
        /// </summary>
        public long LongCount()
        {
            var oldSelect = _query.Select;

            try
            {
                _query.Select = QueryAggregateExpressions.Count.Bind(new BsonDocument());
                var ret = this.ToDocuments().Single()["count"].AsInt64;

                return ret;
            }
            finally
            {
                _query.Select = oldSelect;
            }
        }

        /// <summary>
        /// Returns true/false if query returns any result
        /// </summary>
        public bool Exists()
        {
            var oldSelect = _query.Select;

            try
            {
                _query.Select = QueryAggregateExpressions.Exists.Bind(new BsonDocument());
                var ret = this.ToDocuments().Single()["exists"].AsBoolean;

                return ret;
            }
            finally
            {
                _query.Select = oldSelect;
            }
        }

        #endregion

        #region Execute Into

        public int Into(string newCollection, BsonAutoId autoId = BsonAutoId.ObjectId)
        {
            _query.Into = newCollection;
            _query.IntoAutoId = autoId;

            using (var reader = this.ExecuteReader())
            {
                return reader.Current.AsInt32;
            }
        }

        #endregion
    }
}
