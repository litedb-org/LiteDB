using System.Reflection;
using LiteDB.Engine;

namespace LiteDB.Fuzz.Targets;

/// <summary>
/// The search property deletion maintains: removing or replacing a vector never hides one of its
/// level-zero neighbours that a bounded query found before. It is a delta, checked around each
/// mutation, because an absolute "every stored vector is returned for its own value" does not hold
/// for this index (issue #3156): an unrelated insert can displace a weakly attached vector's only
/// neighbour from the candidate list. A vector counts as found when a Top-8 query for its own value
/// returns it, or eight results at least as close (equal vectors, or larger dot products).
/// The index gives one documented way out: when no candidate can take a link to a hidden neighbour,
/// the mutation commits and counts that vector in <c>$indexes.vectorRelinkFailures</c>. Only that
/// many hidden neighbours are accepted; any other is a failure.
/// </summary>
internal static class VectorNeighborOracle
{
    private static readonly FieldInfo EngineField =
        typeof(LiteDatabase).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly MethodInfo AutoTransaction =
        typeof(LiteEngine).GetMethod("AutoTransaction", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>Document ids of the level-zero neighbours of one document's vector node.</summary>
    internal static int[] Neighbors(LiteDatabase db, string collection, string index, int id)
    {
        // A flagged index retains a graph it no longer maintains: its nodes can point at deleted documents.
        if (Deferred(db)) return Array.Empty<int>();
        var engine = (LiteEngine)EngineField.GetValue(db);
        return (int[])AutoTransaction.MakeGenericMethod(typeof(int[])).Invoke(engine, new object[]
        {
            new Func<TransactionService, int[]>(transaction =>
            {
                var snapshot = transaction.CreateSnapshot(LockMode.Read, collection, false);
                var metadata = snapshot.CollectionPage?.GetVectorIndexMetadata(index);
                if (metadata == null || metadata.Root.IsEmpty) return Array.Empty<int>();
                var lookup = new DatafileLookup(new DataService(snapshot, snapshot.MaxItemsCount), false, null);
                VectorIndexNode Node(PageAddress address) => snapshot.GetPage<VectorIndexPage>(address.PageID).GetNode(address.Index);
                int Id(PageAddress address) => lookup.Load(Node(address).DataBlock)["_id"].AsInt32;
                var seen = new HashSet<PageAddress> { metadata.Root };
                var pending = new Queue<PageAddress>(seen);
                while (pending.Count != 0)
                {
                    var address = pending.Dequeue();
                    var neighbors = Node(address).GetNeighbors(0).ToArray();
                    if (Id(address) == id) return neighbors.Select(Id).ToArray();
                    foreach (var neighbor in neighbors)
                        if (seen.Add(neighbor)) pending.Enqueue(neighbor);
                }
                return Array.Empty<int>();
            })
        });
    }

    internal static bool Deferred(LiteDatabase db) => Index(db)?["vectorRepairDeferred"].AsBoolean ?? false;

    /// <summary>Vectors that committed deletes could not re-link since this engine opened.</summary>
    internal static int RelinkFailures(LiteDatabase db) => Index(db)?["vectorRelinkFailures"].AsInt32 ?? 0;

    internal static void Verify(FuzzContext context, int[] hidden, int reported, string mutation)
    {
        context.Check(hidden.Length <= reported,
            $"Vector {mutation} hid neighbours a bounded query found before it ({reported} reported as not re-linked): " +
            string.Join(", ", hidden) + ".");
    }

    internal static void VerifyNotDeferred(FuzzContext context, LiteDatabase db, int vectors)
    {
        context.Check(!Deferred(db),
            $"The vector index was flagged for deferred repair at {vectors} vectors, far below the census limit.");
    }

    private static BsonDocument Index(LiteDatabase db) => db.Execute(
        "SELECT $ FROM $indexes WHERE collection = 'vectors' AND name = 'embedding_idx'").ToEnumerable()
        .Select(value => value.AsDocument).SingleOrDefault();
}
