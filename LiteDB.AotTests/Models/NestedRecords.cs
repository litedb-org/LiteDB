using System;
using System.Collections.Generic;

#nullable enable
namespace LiteDB.AotTests;

public class NestedPlace
{
    public string? Country { get; set; }
    public virtual string? Note { get; set; }
    protected int NotMapped { get; set; } = 1;
    public static int AlsoNotMapped { get; set; } = 2;
}

/// <summary>Not annotated: the generator finds it through the members that use it.</summary>
public class NestedAddress : NestedPlace
{
    public int Id { get; set; }
    [BsonField("town")] public string? City { get; set; }
    public override string? Note { get; set; }
    [BsonIgnore] public string? Ignored { get; set; }

    /// <summary>The runtime mapper stores a member without a setter of a nested object, but does not read it.</summary>
    public string Label => City + "/" + Country;
    public List<int> Fixed { get; } = [1];
}

public sealed class NestedDerivedAddress : NestedAddress
{
    public int Extra { get; set; } = 7;
}

[BsonSourceGenerated]
public sealed class NestedOrder
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public NestedAddress? Home { get; set; }
    public NestedAddress Work { get; set; } = new() { City = "initial" };
    public List<Line>? Lines { get; set; }
    public Line[]? Array { get; set; }
    public IReadOnlyList<Line?>? ReadOnly { get; set; }
    public Dictionary<string, NestedAddress?>? Places { get; set; }
    public List<List<Line>?>? Groups { get; set; }

    /// <summary>A class declared in another one.</summary>
    public sealed class Line
    {
        public string? Sku { get; set; }
        public int Quantity { get; set; }
        public decimal? Price { get; set; }
        public string?[]? Tags { get; set; }
        public GeneratedScalarState State { get; set; }
    }
}

[BsonSourceGenerated]
public sealed class CollectionShapesRecord
{
    public int Id { get; set; }
    public List<int>? Numbers { get; set; }
    public int[]? NumberArray { get; set; }
    public List<int?>? OptionalNumbers { get; set; }
    public IList<string?>? Texts { get; set; }
    public ICollection<long>? Longs { get; set; }
    public IEnumerable<double>? Doubles { get; set; }
    public IReadOnlyCollection<Guid>? Keys { get; set; }
    public HashSet<string>? Set { get; set; }
    public ISet<int>? NumberSet { get; set; }
    public List<GeneratedScalarState>? States { get; set; }
    public GeneratedScalarState?[]? OptionalStates { get; set; }
    public List<DateTimeOffset?>? Times { get; set; }
    public List<byte[]?>? Blobs { get; set; }
    public List<byte>? Bytes { get; set; }
    public int[][]? Jagged { get; set; }
    public List<List<string?>?>? TextGroups { get; set; }
    public Dictionary<string, int>? Counts { get; set; }
    public IDictionary<string, string?>? Labels { get; set; }
    public Dictionary<string, List<int>?>? Series { get; set; }
    public List<Dictionary<string, object?>?>? Dynamic { get; set; }
    public Dictionary<string, object?>? Values { get; set; }
    public float[]? Vector { get; set; }
    public List<float[]?>? Vectors { get; set; }
}

[BsonSourceGenerated]
public sealed class NodeRecord
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public NodeRecord? Next { get; set; }
    public List<NodeRecord>? Children { get; set; }
}

/// <summary>A type without a member that is always stored, for the depth limit.</summary>
[BsonSourceGenerated]
public sealed class BareNodeRecord
{
    public BareNodeRecord? Next { get; set; }
    public List<BareNodeRecord>? Children { get; set; }
    public Dictionary<string, BareNodeRecord>? Named { get; set; }
    public string? Text { get; set; }
    public List<string?>? Tags { get; set; }
    public string?[]? Codes { get; set; }
    public Dictionary<string, object?>? Values { get; set; }
}

/// <summary>An annotated type that <see cref="AnnotatedOwnerRecord"/> also holds. As a root it stores the members of its base first.</summary>
[BsonSourceGenerated]
public sealed class AnnotatedChildRecord : AnnotatedChildBase
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string Computed => "computed " + Name;
}

public class AnnotatedChildBase
{
    public string? BaseText { get; set; }
}

[BsonSourceGenerated]
public sealed class AnnotatedOwnerRecord
{
    public int Id { get; set; }
    public AnnotatedChildRecord? Child { get; set; }
    public List<AnnotatedChildRecord>? Children { get; set; }
    public ChildWithIgnoredId? Other { get; set; }
}

/// <summary>The ignored property is still the ID for the runtime mapper, so the other one is an ordinary member.</summary>
public class ChildWithIgnoredId
{
    [BsonIgnore] public int Id { get; set; }
    public int ChildWithIgnoredIdId { get; set; }
}

/// <summary>A type of a collection that holds itself. Only the entities it holds have the computed member stored.</summary>
[BsonSourceGenerated]
public sealed class LabeledRecord
{
    public int Id { get; set; }
    public string? Name { get; set; }
    public string Label => "label " + Name;
    public LabeledRecord? Next { get; set; }
    public List<LabeledRecord>? Children { get; set; }
}

public class PartlyHiddenBase
{
    public int Id { get; set; }
    public string? Text { get; set; }
    public string? Other { get; set; }
    public int Number { get; set; }
}

/// <summary>Members that hide properties from neither the runtime mapper nor generated code, which cannot access them.</summary>
public class PartlyHidingPart : PartlyHiddenBase
{
    [BsonIgnore] private new string? Text { get; set; } = "hiding";
    private new readonly string Other = "hiding";
    private new string Number() => Text + Other;
    public override string ToString() => Number();
}

public class PartlyHiddenPart : PartlyHidingPart
{
    [BsonIgnore] private new int Text { get; set; } = 1;
    private new readonly int Number = 2;
    public override string ToString() => base.ToString() + Text + Number;
}

[BsonSourceGenerated]
public sealed class PartlyHiddenRecord : PartlyHidingPart
{
    [BsonIgnore] private new int Text { get; set; } = 1;
    private new readonly int Number = 2;
    public override string ToString() => base.ToString() + Text + Number;
}

[BsonSourceGenerated]
public sealed class PartlyHiddenOwnerRecord
{
    public int Id { get; set; }
    public PartlyHiddenPart? Part { get; set; }
}
