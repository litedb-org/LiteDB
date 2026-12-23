using System.Collections.Generic;

namespace LiteDB.Engine
{
    internal abstract partial class BasePipe
    {
        /// <summary>
        /// Filter the rows of a generated collection. Once most rows match, read each row first and judge its
        /// fields, instead of reading the document once for the filter and again for the row. The strategy decides
        /// as for whole documents. The results are those of <see cref="FilterBorrowed"/> followed by
        /// <see cref="LoadResults"/>: a row that cannot be judged this way goes through those two reads.
        /// </summary>
        protected IEnumerable<BsonDocument> FilterMappedRows(IEnumerable<IndexNode> source, DatafileLookup lookup,
            MappedFilter filter, BorrowedPredicateEvaluator predicate, IReadOnlyList<BsonExpression> filters)
        {
            var strategy = new FullDocumentScanStrategy();
            using var values = new BorrowedValueBuffer(predicate.SlotCount);
            using var reader = lookup.CreateBorrowedReader(predicate);

            foreach (var node in source)
            {
                var row = strategy.UseOwning ? lookup.TryLoadRow(node.DataBlock) : null;
                bool supported, matches;

                try
                {
                    if (row != null)
                    {
                        supported = filter.TryEvaluate(row.Slots, values, _pragmas.Collation, out matches);
                    }
                    else
                    {
                        BorrowedQueryDiagnostics.Examined();
                        BorrowedQueryDiagnostics.Executed();
                        supported = lookup.TryEvaluate(node, reader, predicate, values, _pragmas.Collation, out matches);
                    }
                }
                finally
                {
                    // Keep neither a page nor a text while loading, yielding or in a safepoint.
                    reader.Dispose();
                    values.Reset(predicate.SlotCount);
                }

                if (!supported)
                {
                    BorrowedQueryDiagnostics.FellBack();
                    matches = this.Matches(lookup.Load(node), filters);
                }

                strategy.Observe(matches, !supported);

                if (matches) yield return row ?? lookup.LoadResult(node.DataBlock);

                _transaction.Safepoint();
            }
        }
    }
}
