namespace LiteDB.Engine
{
    /// <summary>
    /// A bounded, query-local probe for scans that cannot avoid owning documents.
    /// Only an entirely matching prefix selects owning filtering; a rejection
    /// in the prefix keeps the borrowed prefilter for the rest of this enumeration.
    /// Owning filtering keeps observing: each rejected row adds
    /// <see cref="MissWeight"/> to a miss debt and each match pays one back, so a
    /// run of <see cref="MissBudget"/>/<see cref="MissWeight"/> misses, or a
    /// sustained match rate below about 80%, returns to borrowed filtering for the
    /// rest of the enumeration. A clustered matching prefix therefore cannot make
    /// every later rejected row materialize. When the borrowed predicate could not
    /// evaluate most prefix rows, returning would mostly add a failed borrowed
    /// attempt before the same materialization, so owning filtering stays.
    /// </summary>
    internal struct FullDocumentScanStrategy
    {
        internal const int ProbeLength = 32;
        internal const int MissWeight = 4;
        internal const int MissBudget = 32;

        private const byte Probing = 0;
        private const byte Owning = 1;
        private const byte Borrowed = 2;

        private int _examined;
        private int _fallbacks;
        private int _missDebt;
        private byte _state;

        internal bool UseOwning => _state == Owning;

        internal void Observe(bool matches, bool fellBack = false)
        {
            switch (_state)
            {
                case Probing:
                    if (fellBack) _fallbacks++;
                    if (!matches) _state = Borrowed;
                    else if (++_examined == ProbeLength) _state = Owning;
                    return;
                case Owning:
                    if (_fallbacks * 2 > ProbeLength) return;
                    if (matches)
                    {
                        if (_missDebt > 0) _missDebt--;
                    }
                    else if ((_missDebt += MissWeight) >= MissBudget)
                    {
                        _state = Borrowed;
                    }
                    return;
            }
        }

        internal static bool CanUse(QueryPlan query) =>
            query.BorrowedFilter != null && query.Fields.Count == 0 &&
            !query.ForUpdate && query.GroupBy == null && !query.Select.All &&
            query.RowAggregate == null && query.VectorScore == null &&
            query.OrderBy == null && query.IncludeBefore.Count == 0 &&
            query.Offset == 0;
    }
}
