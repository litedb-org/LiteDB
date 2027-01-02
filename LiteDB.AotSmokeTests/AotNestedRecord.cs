using System.Collections.Generic;

#nullable enable
namespace LiteDB.AotSmokeTests
{
    /// <summary>Holds entities, collections and itself. Only this type is annotated: the generator finds the others.</summary>
    [BsonSourceGenerated]
    public sealed class AotNestedRecord
    {
        public int Id { get; set; }
        public AotNestedPlace? Place { get; set; }
        public List<AotNestedPlace?>? Places { get; set; }
        public Dictionary<string, AotNestedPlace>? Named { get; set; }
        public Dictionary<string, int>? Counts { get; set; }
        public HashSet<int>? Numbers { get; set; }
        public IReadOnlyList<decimal?>? Amounts { get; set; }
        public AotNativeScalarState[]? States { get; set; }
        public AotNestedRecord? Next { get; set; }
    }

    public sealed class AotNestedPlace
    {
        [BsonField("town")]
        public string? City { get; set; }
        public int[][]? Grid { get; set; }
    }
}
