using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static LiteDB.Constants;

namespace LiteDB
{
    /// <summary>
    /// Represent full query options
    /// </summary>
    public partial class Query
    {
        public BsonExpression Select { get; set; } = BsonExpression.Root;

        public List<BsonExpression> Includes { get; } = new List<BsonExpression>();
        public List<BsonExpression> Where { get; } = new List<BsonExpression>();

        public List<QueryOrder> OrderBy { get; } = new List<QueryOrder>();

        public BsonExpression GroupBy { get; set; } = null;
        public BsonExpression Having { get; set; } = null;

        public int Offset { get; set; } = 0;
        public int Limit { get; set; } = int.MaxValue;
        public bool ForUpdate { get; set; } = false;

        /// <summary>Return the documents as they are stored, without <see cref="EngineSettings.ReadTransform"/>.</summary>
        internal bool SkipReadTransform { get; set; }

        /// <summary>In shared mode, run in the write operation of this thread, if there is one.</summary>
        internal bool ReadOwnWrites { get; set; }

        /// <summary>
        /// In a transaction, read this collection in the state in which the transaction reads the collection named here.
        /// Both can have been changed by one commit after that one was first read.
        /// </summary>
        internal string InStateOf { get; set; }

        /// <summary>
        /// Vector index expression. An expression that cannot be parsed or matched
        /// leaves a hand-built query's ordinary predicates and ordering in effect.
        /// </summary>
        public string VectorField { get; set; } = null;
        public float[] VectorTarget { get; set; } = null;
        public double VectorMaxDistance { get; set; } = double.MaxValue;
        public bool HasVectorFilter => VectorField != null && VectorTarget != null;

        // Only this API-generated predicate may be evaluated with the vector index metric.
        internal BsonExpression VectorFilter { get; set; }
        internal Engine.VectorScoreProjection VectorScore { get; set; }

        public string Into { get; set; }
        public BsonAutoId IntoAutoId { get; set; } = BsonAutoId.ObjectId;

        public bool ExplainPlan { get; set; }

        /// <summary>A query that does not change when the caller goes on building this one.</summary>
        internal Query Copy()
        {
            var copy = new Query
            {
                Select = this.Select,
                GroupBy = this.GroupBy,
                Having = this.Having,
                Offset = this.Offset,
                Limit = this.Limit,
                ForUpdate = this.ForUpdate,
                VectorField = this.VectorField,
                VectorTarget = this.VectorTarget,
                VectorMaxDistance = this.VectorMaxDistance,
                VectorFilter = this.VectorFilter,
                VectorScore = this.VectorScore,
                Into = this.Into,
                IntoAutoId = this.IntoAutoId,
                ExplainPlan = this.ExplainPlan
            };

            copy.Includes.AddRange(this.Includes);
            copy.Where.AddRange(this.Where);
            copy.OrderBy.AddRange(this.OrderBy);

            return copy;
        }

        /// <summary>
        /// [ EXPLAIN ]
        ///    SELECT {selectExpr}
        ///    [ INTO {newcollection|$function} [ : {autoId} ] ]
        ///    [ FROM {collection|$function} ]
        /// [ INCLUDE {pathExpr0} [, {pathExprN} ]
        ///   [ WHERE {filterExpr} ]
        ///   [ GROUP BY {groupByExpr} ]
        ///  [ HAVING {filterExpr} ]
        ///   [ ORDER BY {orderByExpr} [ ASC | DESC ] ]
        ///   [ LIMIT {number} ]
        ///  [ OFFSET {number} ]
        ///     [ FOR UPDATE ]
        /// </summary>
        public string ToSQL(string collection)
        {
            var sb = new StringBuilder();

            if (this.ExplainPlan)
            {
                sb.AppendLine("EXPLAIN");
            }

            sb.AppendLine($"SELECT {this.Select.ExactSource}");

            if (this.Into != null)
            {
                sb.AppendLine($"INTO {this.Into}:{IntoAutoId.ToString().ToLower()}");
            }

            sb.AppendLine($"FROM {collection}");

            if (this.Includes.Count > 0)
            {
                sb.AppendLine($"INCLUDE {string.Join(", ", this.Includes.Select(x => x.ExactSource))}");
            }

            if (this.HasVectorFilter)
            {
                var field = this.VectorField;

                if (!string.IsNullOrEmpty(field))
                {
                    field = field.Trim();

                    if (!field.StartsWith("$", StringComparison.Ordinal))
                    {
                        field = field.StartsWith(".", StringComparison.Ordinal)
                            ? "$" + field
                            : "$." + field;
                    }
                }

                var vectorExpr = $"VECTOR_SIM({field}, [{string.Join(",", this.VectorTarget.Select(x => x.ToString("R", CultureInfo.InvariantCulture)))}])";
                var maxDistance = this.VectorMaxDistance.ToString("R", CultureInfo.InvariantCulture);
                if (this.Where.Count > 0)
                {
                    sb.AppendLine($"WHERE ({JoinConditions(this.Where)}) AND {vectorExpr} <= {maxDistance}");
                }
                else
                {
                    sb.AppendLine($"WHERE {vectorExpr} <= {maxDistance}");
                }
            }
            else if (this.Where.Count > 0)
            {
                sb.AppendLine($"WHERE {JoinConditions(this.Where)}");
            }

            if (this.GroupBy != null)
            {
                sb.AppendLine($"GROUP BY {this.GroupBy.ExactSource}");
            }

            if (this.Having != null)
            {
                sb.AppendLine($"HAVING {this.Having.ExactSource}");
            }

            if (this.OrderBy.Count > 0)
            {
                var orderBy = this.OrderBy
                    .Select(x => $"{x.Expression.ExactSource} {(x.Order == Query.Ascending ? "ASC" : "DESC")}");

                sb.AppendLine($"ORDER BY {string.Join(", ", orderBy)}");
            }

            if (this.Limit != int.MaxValue)
            {
                sb.AppendLine($"LIMIT {this.Limit}");
            }

            if (this.Offset != 0)
            {
                sb.AppendLine($"OFFSET {this.Offset}");
            }

            if (this.ForUpdate)
            {
                sb.AppendLine($"FOR UPDATE");
            }

            return sb.ToString().Trim();
        }
    }
}
