using System.Collections.Generic;

namespace LiteDB.AotTests;

[BsonSourceGenerated]
public sealed class HiddenSetterRecord
{
    public int Id { get; set; }
    public HiddenSetterPart? Part { get; set; }
    public List<HiddenSetterPart>? Parts { get; set; }
}

[BsonSourceGenerated]
public sealed class ThrowingSetterRecord
{
    public int Id { get; set; }
    public ThrowingSetterPart? Part { get; set; }
}

[BsonSourceGenerated]
public sealed class HiddenIdSetterRecord(int id) : HiddenIdSetterBase(id);

[BsonSourceGenerated]
public sealed class NoIdSetterRecord(int id) : NoIdSetterBase(id);
