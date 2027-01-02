namespace LiteDB.Engine
{
    /// <summary>
    /// Gives the filter of a query the fields of a mapped row, so that a row that was read already is not read a
    /// second time to judge it.
    /// </summary>
    internal sealed class MappedFilter
    {
        private readonly BorrowedPredicateEvaluator _predicate;

        /// <summary>For each path of the filter the position of its field in the row.</summary>
        private readonly int[] _fields;

        private MappedFilter(BorrowedPredicateEvaluator predicate, int[] fields)
        {
            _predicate = predicate;
            _fields = fields;
        }

        /// <summary>Null when the filter reads anything but fields the row has, or one that holds nested entities.</summary>
        internal static MappedFilter TryCreate(BorrowedPredicateEvaluator predicate, MappedFields row)
        {
            var fields = new int[predicate.SlotCount];
            foreach (var path in predicate.Paths)
            {
                if (path.Segments.Length != 1) return null;
                var field = row.Find(path.Segments[0], 0);
                if (field < 0 || row.Nested(field) != null) return null;
                fields[path.Slot] = field;
            }
            return new MappedFilter(predicate, fields);
        }

        /// <summary>False when the filter cannot judge a value, as for the same value read from the stored bytes.</summary>
        internal bool TryEvaluate(MappedValues row, BorrowedValueBuffer values, Collation collation, out bool result)
        {
            for (var i = 0; i < _fields.Length; i++) values[i] = Borrow(row[_fields[i]]);
            return _predicate.TryEvaluate(values, collation, out result);
        }

        private static BorrowedBsonValue Borrow(in MappedValue value)
        {
            if (!value.IsPresent) return BorrowedBsonValue.Null;
            switch (value.Type)
            {
                case BsonType.Int32: return BorrowedBsonValue.FromInt32((int)value.Bits.Int64);
                case BsonType.Int64: return BorrowedBsonValue.FromInt64(value.Bits.Int64);
                case BsonType.Double: return BorrowedBsonValue.FromDouble(value.Bits.Double);
                case BsonType.Decimal: return BorrowedBsonValue.FromDecimal(value.Bits.Decimal);
                case BsonType.String: return BorrowedBsonValue.FromString((string)value.Reference);
                case BsonType.Boolean: return BorrowedBsonValue.FromBoolean(value.Bits.Int64 != 0);
                case BsonType.DateTime:
                    return value.Bits.StoredLocal ? BorrowedBsonValue.FromStoredDate(value.Bits.DateTime) : BorrowedBsonValue.FromDateTime(value.Bits.DateTime);
                case BsonType.Guid: return BorrowedBsonValue.FromGuid(value.Bits.Guid);
                default: return BorrowedBsonValue.FromType(value.Type);
            }
        }
    }
}
