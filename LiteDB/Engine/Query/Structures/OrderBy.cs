using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using static LiteDB.Constants;

namespace LiteDB.Engine
{
    /// <summary>
    /// Represent an OrderBy definition
    /// </summary>
    internal class OrderBy
    {
        private readonly OrderByItem[] _segments;

        public OrderBy(OrderByItem[] segments)
        {
            _segments = segments ?? throw new ArgumentNullException(nameof(segments));

            if (_segments.Length == 0)
            {
                throw new ArgumentException("OrderBy requires at least one segment", nameof(segments));
            }
        }

        public IReadOnlyList<OrderByItem> Segments => _segments;

        public BsonExpression PrimaryExpression => _segments[0].Expression;

        public int PrimaryOrder => _segments[0].Order;

        public bool ContainsField(string field)
        {
            foreach (var segment in _segments)
                if (segment.Expression.UsedFields.Contains(field)) return true;
            return false;
        }
    }

    internal class OrderByItem
    {
        private readonly Func<BsonDocument, BsonValue> _keySelector;

        public OrderByItem(BsonExpression expression, int order, Func<BsonDocument, BsonValue> keySelector = null)
        {
            this.Expression = expression ?? throw new ArgumentNullException(nameof(expression));
            this.Order = order;
            _keySelector = keySelector;
        }

        public BsonExpression Expression { get; }

        public int Order { get; }

        public BsonValue ExecuteScalar(BsonDocument document, Collation collation)
        {
            return _keySelector != null ? _keySelector(document) : Expression.ExecuteScalar(document, collation);
        }
    }
}
