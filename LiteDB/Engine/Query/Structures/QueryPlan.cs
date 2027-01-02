using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// This class are result from optimization from QueryBuild in QueryAnalyzer. Indicate how engine must run query - there is no more decisions to engine made, must only execute as query was defined
    /// Contains used index and estimate cost to run
    /// </summary>
    internal class QueryPlan
    {
        public QueryPlan(string collection)
        {
            this.Collection = collection;
        }

        /// <summary>
        /// Get collection name (required)
        /// </summary>
        public string Collection { get; set; } = null;

        /// <summary>
        /// Index used on query (required)
        /// </summary>
        public Index Index { get; set; } = null;

        /// <summary>
        /// Index expression that will be used in index (source only)
        /// </summary>
        public string IndexExpression { get; set; } = null;

        /// <summary>
        /// Get index cost (lower is best)
        /// </summary>
        public uint IndexCost { get; internal set; } = 0; // not calculated

        /// <summary>
        /// If true, gereate document result only with IndexNode.Key (avoid load all document)
        /// </summary>
        public bool IsIndexKeyOnly { get; set; } = false;

        /// <summary>
        /// List of filters of documents
        /// </summary>
        public List<BsonExpression> Filters { get; set; } = new List<BsonExpression>();

        /// <summary>
        /// List of includes must be done BEFORE filter (it's not optimized but some filter will use this include)
        /// </summary>
        public List<BsonExpression> IncludeBefore { get; set; } = new List<BsonExpression>();

        /// <summary>
        /// List of includes must be done AFTER filter (it's optimized because will include result only)
        /// </summary>
        public List<BsonExpression> IncludeAfter { get; set; } = new List<BsonExpression>();

        /// <summary>
        /// Expression to order by resultset
        /// </summary>
        public OrderBy OrderBy { get; set; } = null;

        /// <summary>
        /// Expression to group by document results
        /// </summary>
        public GroupBy GroupBy { get; set; } = null;

        /// <summary>
        /// Transaformation data before return - if null there is no transform (return document)
        /// </summary>
        public Select Select { get; set; }

        internal VectorScoreProjection VectorScore { get; set; }

        internal BorrowedPredicateEvaluator BorrowedFilter { get; set; }

        internal BorrowedScalarEvaluator BorrowedOrderBy { get; set; }

        internal BorrowedProjectionEvaluator BorrowedProjection { get; set; }

        internal RowAggregate RowAggregate { get; set; }

        /// <summary>The fields a generated collection wants instead of whole documents, or null.</summary>
        internal MappedFields MappedFields { get; set; }

        /// <summary>
        /// The query returns whole stored documents and nothing on the way needs one: filters and sort keys
        /// read the stored bytes, and there is no include, projection, grouping or score.
        /// </summary>
        internal bool ReturnsMappedRows =>
            this.MappedFields != null && this.Fields.Count == 0 && this.GroupBy == null &&
            this.Select.Expression.Source == "$" && !this.Select.All &&
            this.RowAggregate == null && this.VectorScore == null &&
            this.IncludeBefore.Count == 0 && this.IncludeAfter.Count == 0 &&
            (this.Filters.Count == 0 || this.BorrowedFilter != null) &&
            (this.OrderBy == null || this.BorrowedOrderBy != null);

        internal bool UseIndexAggregate { get; set; }

        /// <summary>
        /// Conditions of a query on a write snapshot that its index answers, so that <see cref="Filters"/> does not have them
        /// </summary>
        internal IReadOnlyList<BsonExpression> IndexConditions { get; set; } = Array.Empty<BsonExpression>();

        /// <summary>
        /// True if the result combines documents. The source alone, as in Query().Select("*"), returns them one by one.
        /// </summary>
        internal bool IsComputed => this.GroupBy != null || (this.Select.All && this.Select.Expression.Type != BsonExpressionType.Source);

        /// <summary>
        /// Get fields name that will be deserialize from disk
        /// </summary>
        public HashSet<string> Fields { get; set; }

        /// <summary>
        /// Limit resultset
        /// </summary>
        public int Limit { get; set; } = int.MaxValue;

        /// <summary>
        /// Skip documents before returns
        /// </summary>
        public int Offset { get; set; }

        /// <summary>
        /// Indicate this query is for update (lock mode = Write)
        /// </summary>
        public bool ForUpdate { get; set; } = false;

        #region Get Query Pipeline and document lookup implementation

        /// <summary>
        /// Select corrent pipe
        /// </summary>
        public BasePipe GetPipe(TransactionService transaction, Snapshot snapshot, SortDisk tempDisk, EnginePragmas pragmas, uint maxItemsCount)
        {
            if (this.UseIndexAggregate)
                return new IndexAggregatePipe(transaction, tempDisk, pragmas, maxItemsCount);
            if (this.GroupBy == null)
            {
                return new QueryPipe(transaction, this.GetLookup(snapshot, pragmas, maxItemsCount), tempDisk, pragmas, maxItemsCount);
            }
            else
            {
                return new GroupByPipe(transaction, this.GetLookup(snapshot, pragmas, maxItemsCount), tempDisk, pragmas, maxItemsCount);
            }
        }

        /// <summary>
        /// Get corrent IDocumentLookup
        /// </summary>
        public IDocumentLookup GetLookup(Snapshot snapshot, EnginePragmas pragmas, uint maxItemsCount)
        {
            var data = new DataService(snapshot, maxItemsCount);
            var indexer = new IndexService(snapshot, pragmas.Collation, maxItemsCount);

            if (this.Index is VectorIndexQuery vector)
            {
                vector.ConfigureLookup(data, pragmas.UtcDate, this.Fields);
                return vector;
            }

            // define document loader
            // if index are VirtualIndex - it's also lookup document
            if (!(this.Index is IDocumentLookup lookup))
            {
                if (this.IsIndexKeyOnly)
                {
                    lookup = new IndexLookup(indexer, this.Fields.OnlyItem(), new DatafileLookup(data, true, this.Fields), pragmas.UtcDate);
                }
                else
                {
                    lookup = new DatafileLookup(data, pragmas.UtcDate, this.Fields);
                }
            }

            return lookup;
        }

        #endregion  

        #region Execution Plan

        /// <summary>
        /// Get detail about execution plan for this query definition
        /// </summary>
        public BsonDocument GetExecutionPlan()
        {
            var doc = new BsonDocument
            {
                ["collection"] = this.Collection,
                ["snaphost"] = this.ForUpdate ? "write" : "read",
                ["pipe"] = this.UseIndexAggregate ? "indexAggregatePipe" : this.GroupBy == null ? "queryPipe" : "groupByPipe"
            };

            doc["index"] = new BsonDocument
            {
                ["name"] = this.Index.Name,
                ["expr"] = this.IndexExpression,
                ["order"] = this.Index.Order,
                ["mode"] = this.Index.ToString(),
                ["cost"] = (int)this.IndexCost // uint.MaxValue (-1) mean not analyzed
            };

            doc["lookup"] = new BsonDocument
            {
                ["loader"] = this.UseIndexAggregate ? "none" : this.Index is IndexVirtual ? "virtual" : (this.IsIndexKeyOnly ? "index" : "document"),
                ["fields"] =
                    this.UseIndexAggregate ? new BsonArray() : this.Fields.Count == 0 ? new BsonValue("$") :
                    (BsonValue)new BsonArray(this.Fields.Select(x => new BsonValue(x))),
            };

            doc["borrowed"] = new BsonDocument
            {
                ["filter"] = this.BorrowedFilter != null,
                ["orderBy"] = this.BorrowedOrderBy != null,
                ["projection"] = this.BorrowedProjection != null,
                ["aggregate"] = this.RowAggregate != null && !this.UseIndexAggregate
            };

            if (this.IncludeBefore.Count > 0)
            {
                doc["includeBefore"] = new BsonArray(this.IncludeBefore.Select(x => new BsonValue(x.ExactSource)));
            }

            if (this.Filters.Count > 0)
            {
                doc["filters"] = new BsonArray(this.Filters.Select(x => new BsonValue(x.ExactSource)));
            }

            if (this.OrderBy != null)
            {
                doc["orderBy"] = new BsonArray(this.OrderBy.Segments.Select(x => new BsonDocument
                {
                    ["expr"] = x.Expression.ExactSource,
                    ["order"] = x.Order,
                }));
            }

            if (this.Limit != int.MaxValue)
            {
                doc["limit"] = this.Limit;
            }

            if (this.Offset != 0)
            {
                doc["offset"] = this.Offset;
            }

            if (this.IncludeAfter.Count > 0)
            {
                doc["includeAfter"] = new BsonArray(this.IncludeAfter.Select(x => new BsonValue(x.ExactSource)));
            }

            if (this.GroupBy != null)
            {
                var group = new BsonDocument
                {
                    ["expr"] = this.GroupBy.Expression.ExactSource,
                    ["having"] = this.GroupBy.Having?.ExactSource,
                    ["select"] = this.GroupBy.Select?.ExactSource
                };

                if (this.GroupBy.OrderBy != null)
                {
                    group["orderBy"] = new BsonArray(this.GroupBy.OrderBy.Segments.Select(x => new BsonDocument
                    {
                        ["expr"] = x.Expression.ExactSource,
                        ["order"] = x.Order
                    }));
                }

                doc["groupBy"] = group;
            }
            else
            {
                doc["select"] = new BsonDocument
                {
                    ["expr"] = this.Select.Expression.ExactSource,
                    ["all"] = this.Select.All
                };
            }

            return doc;
        }

        #endregion
    }
}
