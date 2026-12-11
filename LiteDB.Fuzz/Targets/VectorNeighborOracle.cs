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

    internal static void Verify(FuzzContext context, IEnumerable<int> foundBefore, Func<int, bool> finds, string mutation)
    {
        var hidden = foundBefore.Where(id => !finds(id)).ToArray();
        context.Check(hidden.Length == 0,
            $"Vector {mutation} hid neighbours a bounded query found before it: {string.Join(", ", hidden)}.");
    }
}
