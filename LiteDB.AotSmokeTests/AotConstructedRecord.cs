using System.Collections.Generic;
using LiteDB.AotTests;

#nullable enable
namespace LiteDB.AotSmokeTests
{
    /// <summary>Generated code reaches the members of this type that C# does not let it use through UnsafeAccessor.</summary>
    [BsonSourceGenerated]
    public sealed record AotConstructedRecord(int Id, string? Name, AotConstructedPart? Part)
    {
        public required string Required { get; init; } = "initial";
        public int? Optional { get; init; } = 5;
    }

    public sealed class AotConstructedPart
    {
        private AotConstructedPart() => Created = "by its constructor";

        public AotConstructedPart(string? text, List<int> numbers) : this()
        {
            Name = text;
            Values = numbers;
        }

        public string? Name { get; private set; }
        public List<int>? Values { get; private set; }

        [BsonIgnore]
        public string Created { get; }
    }

    /// <summary>The compiler does not know whether these classes of another project have setters. Only the runtime tells.</summary>
    [BsonSourceGenerated]
    public sealed class AotHiddenSetterRecord(int id) : HiddenIdSetterBase(id)
    {
        public HiddenSetterPart? Part { get; set; }
        public ThrowingSetterPart? Throwing { get; set; }
    }

    [BsonSourceGenerated]
    public sealed class AotNoSetterRecord(int id) : NoIdSetterBase(id);
}
