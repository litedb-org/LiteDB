using System;
using System.Collections.Generic;
using System.Linq;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    internal partial class QueryOptimization
    {
        /// <summary>
        /// Try select index based on lowest cost or GroupBy/OrderBy reuse - use this priority order:
        /// - Get lowest index cost used in WHERE expressions (will filter data)
        /// - If there is no candidate, try get:
        ///     - Same of GroupBy
        ///     - Same of OrderBy
        ///     - Prefered single-field (when no lookup neeed)
        /// </summary>
        private IndexCost ChooseIndex(HashSet<string> fields)
        {
            // A LegacyIndexScan keeps the old comparer's skip lists: scan the primary
            // key's level-zero chain and filter/sort every term in memory instead.
            if (!_indexesOrdered)
            {
                new IndexService(_snapshot, _collation, uint.MaxValue).EnsureEndsAtTail(_snapshot.CollectionPage.PK);
                return null;
            }

            var indexes = this.GetScalarIndexes();

            // Date keys can be outdated until the file is migrated. Only the index that the query would use is
            // examined, so that a damaged one cannot break queries that do not need it.
            while (true)
            {
                _booleanCoveredTerms = null;
                var lowest = this.ChooseIndex(indexes, fields);
                if (lowest == null || lowest.Index is IndexEmpty) return lowest;
                var index = indexes.First(x => x.Name == lowest.Index.Name);
                // wrong date keys do not affect a seek for an _id without dates
                var ids = index.Name != "_id" ? null :
                    lowest.Index is IndexEquals equals ? new BsonArray { equals.Value } : (lowest.Index as IndexIn)?.Values;
                if (ids?.Any(IndexDateKeys.HasDate) == false) return lowest;
                if (this.HasCurrentDates(index)) return lowest;
                if (ids != null) return new IndexCost(index, null, new IndexOutdatedPrimary(index.Name, ids, _snapshot, _dateKeys));
                indexes = indexes.Where(x => x != index).ToArray();
            }
        }

        private IndexCost ChooseIndex(CollectionIndex[] indexes, HashSet<string> fields)
        {
            // check for lowest index cost
            IndexCost lowest = this.ChooseDisjunctionIndex(indexes);
            var combined = this.ChooseConstraintIndex(indexes, out var covered);
            if (combined != null && (lowest == null || combined.Cost <= lowest.Cost)) lowest = combined;

            // test all possible predicates in terms
            foreach (var expr in _terms)
            {
                if (!expr.IsPredicate) continue;
                if (covered?.Contains(expr) == true) continue;
                if (_booleanCoveredTerms?.Contains(expr) == true) continue;
                ENSURE(expr.Left != null && expr.Right != null, "predicate expression must has left/right expressions");
                var index = FindPredicateIndex(indexes, expr, out var value);
                var holdsMore = index == null && expr.IsANY && expr.Right.IsValue;
                if (holdsMore)
                {
                    index = FindWiderIndex(indexes, expr.Left);
                    value = expr.Right;
                }
                if (index == null) continue;

                // calculate index score and store highest score
                IndexCost current;
                try { current = new IndexCost(index, expr, value, _collation, holdsMore); }
                catch (LiteException ex) when (ex.ErrorCode == LiteException.INVALID_FORMAT)
                {
                    // PARSED refuses its text. The filter decides whether a document reaches it: `text != null && ...`.
                    continue;
                }

                if (lowest == null || current.Cost < lowest.Cost)
                {
                    lowest = current;
                }
            }

            // if no index found, try use same index in orderby/groupby/preferred
            if (lowest == null)
            {
                // if query contains a single field used, give preferred if this index exists
                var single = fields.Count == 1 ? fields.OnlyItem() : null;
                var preferred = single != null && !IsIncludedRootField(single) ? GetFieldIndexExpression(single) : null;
                var orderByExpr = _query.OrderBy.Count > 0 ? _query.OrderBy[0].Expression : null;
                var index =
                    this.FindStoredIndex(indexes, _query.GroupBy) ??
                    this.FindStoredIndex(indexes, orderByExpr) ??
                    FindWiderIndex(indexes, orderByExpr) ??
                    FindPreferredIndex(indexes, preferred);

                if (index != null)
                {
                    var keyExpression = IndexExpressionIdentity.Matches(index.Expression, _query.GroupBy) ? _query.GroupBy :
                        IndexExpressionIdentity.Matches(index.Expression, orderByExpr) ? orderByExpr : null;
                    // The preferred expression is now a canonical, escaped root
                    // field path; it cannot denote a multikey or computed expression.
                    lowest = new IndexCost(index, keyExpression, scalarKeys: preferred != null && string.Equals(index.Expression, preferred, StringComparison.OrdinalIgnoreCase));
                }
            }

            return lowest;
        }

        // Keys that an expression computed can be outdated until the file is migrated.
        private bool HasCurrentKeys(CollectionIndex index) =>
            _computedKeysCurrent || IndexExpressionIdentity.IsMemberPath(index.BsonExpr);

        /// <summary>
        /// Indexes such as HOUR($.t) are built from local dates, but with UtcDate this query computes with UTC dates. Where
        /// local time is UTC, both are the same.
        /// </summary>
        private bool HoldsOtherDateParts(CollectionIndex index) =>
            _utcDate && index.Name != "_id" && !IsLocalTimeUtc() && (IndexDateKind.ReadsDateParts(index.BsonExpr) ||
                (IndexDateKind.HasSum(index.BsonExpr) && this.NeedsExactDates(index)));

        /// <summary>
        /// The keys of this index can be dates that are off by a change of summer time. This matters if a condition compares
        /// them with a date: numbers and texts are on one side of all dates. It also matters for groups, which need equal keys
        /// next to each other. Known limits: ORDER BY, and keys that are made from such a date, such as `STRING($.t + 1)`.
        /// </summary>
        private bool NeedsExactDates(CollectionIndex index)
        {
            return (_query.GroupBy?.IsScalar == true && IsKey(_query.GroupBy)) || _terms.Any(ComparesWithDate);

            bool IsKey(BsonExpression side) => side != null &&
                (this.MatchesStoredIndex(index.Expression, side) || IndexExpressionIdentity.HoldsMore(index.Expression, side));

            bool ComparesWithDate(BsonExpression condition)
            {
                if (condition.Type == BsonExpressionType.And || condition.Type == BsonExpressionType.Or)
                    return ComparesWithDate(condition.Left) || ComparesWithDate(condition.Right);

                return condition.IsPredicate && ((IsKey(condition.Left) && this.HoldsDate(condition.Right)) ||
                    (IsKey(condition.Right) && this.HoldsDate(condition.Left)));
            }
        }

        private bool HoldsDate(BsonExpression side)
        {
            if (!side.IsValue) return false;

            try
            {
                // the content of a container inside is not searched: it can have any depth
                return side.Execute(_collation).Any(x => IsDateOrContainer(x) && (!x.IsArray || x.AsArray.Any(IsDateOrContainer)));
            }
            catch (Exception)
            {
                // the error belongs to the documents that reach this condition, not to the plan
                return true;
            }

            bool IsDateOrContainer(BsonValue value) => value != null && (value.IsDateTime || value.IsDocument || value.IsArray);
        }

        private static bool IsLocalTimeUtc()
        {
            var zone = TimeZoneInfo.Local;

            return zone.BaseUtcOffset == TimeSpan.Zero && zone.GetAdjustmentRules().Length == 0;
        }

        /// <summary>
        /// Get indexes this query may use, in collection page order: that order decides between equal costs
        /// </summary>
        private CollectionIndex[] GetScalarIndexes()
        {
            var stored = _snapshot.CollectionPage.GetCollectionIndexes();
            var indexes = new CollectionIndex[stored.Count];
            stored.CopyTo(indexes, 0);

            var count = 0;
            foreach (var index in indexes)
            {
                if (index.IndexType == 0 && !index.ReadsParameters && this.HasCurrentKeys(index) && !this.HoldsOtherDateParts(index) &&
                    !this.IsChangedByInclude(index)) indexes[count++] = index;
            }

            if (count < indexes.Length) Array.Resize(ref indexes, count);
            return indexes;
        }

        private bool IsChangedByInclude(CollectionIndex index)
        {
            foreach (var include in _query.Includes)
                if (IncludeChangesIndex(include, index.BsonExpr)) return true;
            return false;
        }

        private static CollectionIndex FindWiderIndex(CollectionIndex[] indexes, BsonExpression expression)
        {
            foreach (var index in indexes)
                if (IndexExpressionIdentity.HoldsMore(index.Expression, expression)) return index;
            return null;
        }

        private static CollectionIndex FindPreferredIndex(CollectionIndex[] indexes, string preferred)
        {
            if (preferred == null) return null;
            foreach (var index in indexes)
                if (string.Equals(index.Expression, preferred, StringComparison.OrdinalIgnoreCase)) return index;
            return null;
        }

        private bool HasCurrentDates(CollectionIndex index) => _dateKeys == null || _dateKeys.IsCurrent(_snapshot, index);

        private CollectionIndex FindPredicateIndex(CollectionIndex[] indexes, BsonExpression expression, out BsonExpression value)
        {
            value = null;
            var enumerable = !expression.Left.IsScalar && expression.Right.IsScalar;
            if (enumerable && !expression.IsANY) return null;
            // Preserve the previous left-side preference across all candidate indexes.
            if (expression.Right.IsValue)
            {
                var index = this.FindStoredIndex(indexes, expression.Left);
                if (index != null) { value = expression.Right; return index; }
            }
            if (!enumerable && expression.Left.IsValue)
            {
                var index = this.FindStoredIndex(indexes, expression.Right);
                if (index != null) { value = expression.Left; return index; }
            }
            return null;
        }

        private static string GetFieldIndexExpression(string field) =>
            IndexExpressionIdentity.RootFieldSource(field);

        private static bool IsFieldIndex(string expression, string field) =>
            expression != null && string.Equals(expression, GetFieldIndexExpression(field), StringComparison.OrdinalIgnoreCase);

    }
}
