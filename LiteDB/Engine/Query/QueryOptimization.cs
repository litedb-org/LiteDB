using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Class that optimize query transforming user "Query" into "QueryPlan"
    /// </summary>
    internal partial class QueryOptimization
    {
        private readonly Snapshot _snapshot;
        private readonly Query _query;
        private readonly Collation _collation;
        private readonly bool _indexesOrdered;
        private readonly bool _computedKeysCurrent;
        private readonly bool _utcDate;
        private readonly IndexDateKeys _dateKeys;
        private readonly QueryPlan _queryPlan;
        private readonly List<BsonExpression> _terms = new List<BsonExpression>();
        private bool _vectorOrderConsumed;
        private bool _vectorPrimaryOrderMatched;

        public QueryOptimization(Snapshot snapshot, Query query, IEnumerable<BsonDocument> source, Collation collation,
            bool indexesOrdered = true, bool computedKeysCurrent = true, bool utcDate = false,
            IndexDateKeys dateKeys = null)
        {
            if (query.Select == null) throw new ArgumentNullException(nameof(query.Select));

            _snapshot = snapshot;
            _query = query;
            _collation = collation;
            _indexesOrdered = indexesOrdered;
            _computedKeysCurrent = computedKeysCurrent;
            _utcDate = utcDate;
            _dateKeys = dateKeys;

            _queryPlan = new QueryPlan(snapshot.CollectionName)
            {
                // define index only if source are external collection
                Index = source != null ? new IndexVirtual(source) : null,
                Select = new Select(_query.Select, _query.Select.UseSource),
                ForUpdate = query.ForUpdate,
                Limit = query.Limit,
                Offset = query.Offset,
                VectorScore = query.VectorScore
            };
        }

        /// <summary>
        /// Build QueryPlan instance based on QueryBuilder fields
        /// - Load used fields in all expressions
        /// - Select best index option
        /// - Fill includes 
        /// - Define orderBy
        /// - Define groupBy
        /// </summary>
        public QueryPlan ProcessQuery()
        {
            // split where expressions into TERMs (splited by AND operator)
            this.SplitWherePredicateInTerms();

            // do terms optimizations
            this.OptimizeTerms();

            // define Fields
            this.DefineQueryFields();

            // define Index, IndexCost, IndexExpression, IsIndexKeyOnly + Where (filters - index)
            this.DefineIndex();

            // define OrderBy
            this.DefineOrderBy();

            // define GroupBy
            this.DefineGroupBy();

            // define IncludeBefore + IncludeAfter
            this.DefineIncludes();

            // make the ownership boundary explicit in the physical plan
            this.DefineBorrowedExecution();

            this.DefineRowAggregate();

            return _queryPlan;
        }

        #region Split Where

        /// <summary>
        /// Fill terms from where predicate list
        /// </summary>
        private void SplitWherePredicateInTerms()
        {
            void add(BsonExpression predicate)
            {
                // do not accept source * in WHERE
                if (predicate.UseSource)
                {
                    throw new LiteException(0, $"WHERE filter can not use `*` expression in `{predicate.Source}");
                }

                // add expression in where list breaking AND statments
                if (predicate.IsPredicate || predicate.Type == BsonExpressionType.Or)
                {
                    _terms.Add(predicate);
                }
                else if (predicate.Type == BsonExpressionType.And)
                {
                    if (TryEvaluateBoolean(predicate.Right, out var right) && !right)
                    {
                        _terms.Add(predicate); // Preserve evaluation of the left before false.
                        return;
                    }
                    var left = predicate.Left;
                    var rhs = predicate.Right;

                    add(left);
                    add(rhs);
                }
                else
                {
                    throw LiteException.InvalidExpressionTypePredicate(predicate);
                }
            }

            // check all where predicate for AND operators
            foreach(var condition in _query.Where)
            {
                // rows can be tested until the end of a loop, while the caller can change the parameters.
                // The vector filter is found again by its reference, and only the query itself knows it.
                var original = this.TestsRowsAgain && !SelectsOneRow(condition) && !ReferenceEquals(condition, _query.VectorFilter) ?
                    IsolateParameters(condition) : condition;
                if (original.UseSource) { add(original); continue; }
                var predicate = this.SimplifyPredicate(original, out var constant);
                if (!constant.HasValue) add(predicate);
                else if (!constant.Value)
                {
                    if (_terms.Count == 0) _constantFalse = true;
                    else _terms.Add(predicate);
                }
            }
        }

        /// <summary>
        /// Do some pre-defined optimization on terms to convert expensive filter in indexable filter
        /// </summary>
        private void OptimizeTerms()
        {
            // simple optimization
            for (var i = 0; i < _terms.Count; i++)
            {
                var term = _terms[i];

                // convert: { [Enum] ANY = [Path] } to { [Path] IN ARRAY([Enum]) }
                // very used in LINQ expressions: `query.Where(x => ids.Contains(x.Id))`
                if (term.Left?.IsScalar == false &&
                    term.IsANY &&
                    term.Type == BsonExpressionType.Equal &&
                    term.Right?.Type == BsonExpressionType.Path)
                {
                    _terms[i] = this.NormalizeContainsTerm(term);
                }
            }
        }

        #endregion

        #region Document Fields

        /// <summary>
        /// Load all fields that must be deserialize from document.
        /// </summary>
        private void DefineQueryFields()
        {
            // load only query fields (an empty set loads the whole document)
            var fields = _queryPlan.Fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // once the whole document is selected, no other expression can add a field
            if (_query.Select.UsedFields.Contains("$")) return;

            // include all fields detected in all used expressions
            fields.AddRange(_query.Select.UsedFields);
            foreach (var term in _terms) fields.AddRange(term.UsedFields);
            foreach (var include in _query.Includes) fields.AddRange(include.UsedFields);
            fields.AddRange(_query.GroupBy?.UsedFields);
            fields.AddRange(_query.Having?.UsedFields);
            foreach (var order in _query.OrderBy) fields.AddRange(order.Expression.UsedFields);

            // if contains $, all fields must be deserialized
            if (fields.Contains("$"))
            {
                fields.Clear();
            }
        }

        #endregion

        #region Index Definition

        private void DefineIndex()
        {
            // selected expression to be used as index (from _terms)
            BsonExpression selected = null;
            IReadOnlyCollection<BsonExpression> consumed = null;

            // if index are not defined yet, get index
            if (_queryPlan.Index == null)
            {
                if (this.TrySelectVectorIndex(out var vectorIndex, out selected))
                {
                    _queryPlan.Index = vectorIndex;
                    _queryPlan.IndexCost = vectorIndex.GetCost(null);
                    _queryPlan.IndexExpression = vectorIndex.Expression;
                }
                else
                {
                    // try select best index (if return null, there is no good choice)
                    var indexCost = this.ChooseIndex(_queryPlan.Fields);

                    // if found an index, use-it
                    if (indexCost != null)
                    {
                        _queryPlan.Index = indexCost.Index;
                        _queryPlan.IndexCost = indexCost.Cost;
                        // a wrong key must not be returned instead of the _id
                        _queryPlan.IndexExpression = indexCost.Index is IndexOutdatedPrimary ? null : indexCost.IndexExpression;
                    }
                    else
                    {
                        // if has no index to use, use full scan over _id
                        var pk = _snapshot.CollectionPage.PK;

                        _queryPlan.Index = new IndexAll("_id", Query.Ascending);
                        _queryPlan.IndexCost = _queryPlan.Index.GetCost(pk);
                        // without the expression, the order of its keys is not used
                        _queryPlan.IndexExpression = this.HasCurrentDates(pk) ? "$._id" : null;
                    }

                    // get selected expression used as index
                    selected = indexCost?.KeepsFilter == true ? null : indexCost?.Expression;
                    consumed = indexCost?.ConsumedExpressions;
                }
            }
            else
            {
                ENSURE(_queryPlan.Index is IndexVirtual, "pre-defined index must be only for virtual collections");

                _queryPlan.IndexCost = 0;
            }

            // if is only 1 field to deserialize and this field are same as index, use IndexKeyOnly = rue
            // Legacy-ordered keys may also be stale, so a LegacyIndexScan reads documents.
            if (_indexesOrdered && !(_queryPlan.Index is VectorIndexQuery) && _queryPlan.Fields.Count == 1 && IsFieldIndex(_queryPlan.IndexExpression, _queryPlan.Fields.OnlyItem()))
            {
                // best choice - no need lookup for document (use only index)
                _queryPlan.IsIndexKeyOnly = true;
            }

            // fill filter using all expressions (remove selected term used in Index)
            foreach (var term in _terms)
            {
                if (term != selected && (consumed == null || !consumed.Contains(term))) _queryPlan.Filters.Add(term);
            }
            // a row that changes while the query is open is tested again. The vector index tests rows itself, with its own metric.
            if (_snapshot.Mode == LockMode.Write && !(_queryPlan.Index is VectorIndexQuery))
            {
                _queryPlan.IndexConditions = _terms.Except(_queryPlan.Filters).ToArray();
            }

            if (_constantFalse) this.UseEmptyInput();
        }

        #endregion

        #region OrderBy / GroupBy Definition

        /// <summary>
        /// Define OrderBy optimization (try re-use index)
        /// </summary>
        private void DefineOrderBy()
        {
            if (_query.OrderBy.Count == 0)
            {
                // Unbounded WhereNear preserves metric ranking through the normal sorter.
                if (_query.GroupBy == null && _queryPlan.Index is VectorIndexQuery vector && vector.RequiresSort)
                {
                    _queryPlan.OrderBy = new OrderBy(new[] { vector.CreateOrderByItem(Query.Ascending) });
                }
                return;
            }

            var segments = new OrderByItem[_query.OrderBy.Count];
            for (var i = 0; i < segments.Length; i++)
            {
                segments[i] = new OrderByItem(_query.OrderBy[i].Expression, _query.OrderBy[i].Order);
            }
            if (_vectorOrderConsumed) return;

            if (_vectorPrimaryOrderMatched)
            {
                // Retain the metric score as the primary key so ThenBy only breaks score ties.
                // Re-evaluating VECTOR_SIM here would replace Euclidean/dot-product scores with cosine.
                var index = (VectorIndexQuery)_queryPlan.Index;
                segments[0] = index.CreateOrderByItem(segments[0].Order);
            }

            var orderBy = new OrderBy(segments);

            // if index expression are same as primary OrderBy segment, use index order configuration
            if (_indexesOrdered && !orderBy.PrimaryExpression.RequiresExactSort && !(_queryPlan.Index is VectorIndexQuery) &&
                (MatchesStoredIndex(_queryPlan.IndexExpression, orderBy.PrimaryExpression) ||
                    IndexExpressionIdentity.HoldsMore(_queryPlan.IndexExpression, orderBy.PrimaryExpression)))
            {
                _queryPlan.Index.Order = orderBy.PrimaryOrder;

                if (orderBy.Segments.Count == 1)
                {
                    orderBy = null;
                }
            }

            // otherwise, query.OrderBy will be set according user defined
            _queryPlan.OrderBy = orderBy;
        }

        /// <summary>
        /// Define GroupBy optimization (try re-use index)
        /// </summary>
        private void DefineGroupBy()
        {
            if (_query.GroupBy == null) return;

            if (_query.Includes.Count > 0) throw new NotSupportedException("GROUP BY expression do not support INCLUDE");

            // rows are grouped while the loop runs
            var expression = this.TestsRowsAgain ? IsolateParameters(_query.GroupBy) : _query.GroupBy;
            var select = _queryPlan.Select.Expression;
            // SQL SELECT collects enumerable expressions into one array per group.
            // Match that behavior for fluent SELECT * without changing the caller's query.
            if (!select.IsScalar) select = BsonExpression.Create("ARRAY(" + select.ExactSource + ")", select.Parameters);
            var having = _query.Having;
            var groupOrderBy = (OrderBy)null;

            // if groupBy use same expression in index, no additional ordering is required before grouping
            if (_indexesOrdered && !(_queryPlan.Index is VectorIndexQuery) && IndexExpressionIdentity.Matches(_queryPlan.IndexExpression, expression))
            {
                // index already provides grouped ordering
            }
            else
            {
                // create orderBy expression
                groupOrderBy = new OrderBy(new[] { new OrderByItem(expression, Query.Ascending) });
            }

            // the pipe writes the current group key into these expressions' parameters, so each one gets
            // a private document rather than the one the caller passed to Execute
            select = IsolateParameters(select);
            having = IsolateParameters(having);

            if (_queryPlan.OrderBy != null)
            {
                var segments = new OrderByItem[_queryPlan.OrderBy.Segments.Count];
                for (var i = 0; i < segments.Length; i++)
                {
                    var segment = _queryPlan.OrderBy.Segments[i];
                    segments[i] = new OrderByItem(IsolateParameters(segment.Expression), segment.Order);
                }
                _queryPlan.OrderBy = new OrderBy(segments);
            }

            _queryPlan.GroupBy = new GroupBy(expression, select, having, groupOrderBy);
        }

        #endregion

        /// <summary>
        /// Will define each include to be run BEFORE where (worst) OR AFTER where (best)
        /// </summary>
        private void DefineIncludes()
        {
            foreach(var include in _query.Includes)
            {
                // includes always has one single field
                var field = include.UsedFields.OnlyItem();

                // test if field are using in any filter or orderBy
                var used = _queryPlan.OrderBy?.ContainsField(field) ?? false;
                foreach (var filter in _queryPlan.Filters) used |= filter.UsedFields.Contains(field);

                if (used)
                {
                    _queryPlan.IncludeBefore.Add(include);
                }

                // in case of using OrderBy this can eliminate IncludeBefre - this need be added in After
                if (!used || _queryPlan.OrderBy != null)
                {
                    _queryPlan.IncludeAfter.Add(include);
                }
            }
        }
    }
}
