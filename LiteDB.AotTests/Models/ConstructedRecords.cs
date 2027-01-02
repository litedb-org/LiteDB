using System;
using System.Collections.Generic;

#nullable enable
namespace LiteDB.AotTests;

/// <summary>Defaults of parameters are not used by either mapper: a missing field gives the default of the type.</summary>
[BsonSourceGenerated]
public sealed record PositionalRecord(int Id, string? Name, double? Score, List<string?>? Tags, ConstructedPoint? Place, GeneratedScalarState State = GeneratedScalarState.Completed)
{
    public string? Extra { get; set; } = "extra";
    public Dictionary<string, ConstructedPoint>? Points { get; init; }
}

public record ConstructedBase(int X);

/// <summary>Passes a parameter to its base, so the property of X belongs to that type.</summary>
public record ConstructedPoint(int X, long Y, [property: BsonField("text")] string? Label = "label") : ConstructedBase(X)
{
    public long Sum => X + Y;
    public int[]? Path { get; init; } = [7];
}

public class InitialValuesBase
{
    public string? BaseText { get; protected set; } = "base";
    public long Shared { get; init; } = 9;
}

/// <summary>Members that only a constructor or an object initializer can set in C#, each with an initial value.</summary>
[BsonSourceGenerated]
public sealed class InitialValuesRecord
{
    public int Id { get; init; }
    public required string? Name { get; init; } = "name";
    public required int Number { get; set; } = 5;
    public DateTimeOffset? Time { get; init; } = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
    public List<int>? Numbers { get; init; } = [1];
    public string?[]? Texts { get; init; } = ["initial"];
    public string? Hidden { get; private set; } = "hidden";
    public InitialValuesPart? Part { get; init; } = new InitialValuesPart { Text = "part", Count = 3 };
    [BsonIgnore] public required string Ignored { get; init; } = "ignored";

    public InitialValuesRecord Hide(string? value)
    {
        Hidden = value;
        return this;
    }
}

/// <summary>An annotated type stores the members of its base first and no computed ones, whatever its constructor.</summary>
[BsonSourceGenerated]
public sealed class InheritedInitialValuesRecord : InitialValuesBase
{
    public InheritedInitialValuesRecord(int id, string? label) => (Id, Label) = (id, label + "/" + BaseText);

    public int Id { get; init; }
    public string? Label { get; }
    public string Computed => "computed";
}

public class InitialValuesPart : InitialValuesBase
{
    public required string? Text { get; init; } = "text";
    public required int? Count { get; set; } = 1;
    public decimal Amount { get; internal set; } = 2.5m;
}

/// <summary>Only the constructor can give this type its values, one of them derived from another member.</summary>
[BsonSourceGenerated]
public sealed class ImmutableRecord
{
    public ImmutableRecord(string? name, int id, string? key, int length, ImmutablePart? part)
    {
        Id = id;
        Name = name?.ToUpperInvariant();
        Key = key;
        Length = length;
        Part = part;
    }

    public int Id { get; }
    public string? Name { get; }
    [BsonField("k")] public string? Key { get; }
    public int Length { get; }
    public ImmutablePart? Part { get; }
}

public sealed class ImmutablePart
{
    private ImmutablePart(int number) => Number = number;

    [BsonCtor]
    public ImmutablePart(int number, IReadOnlyList<int>? items) : this(number) => Items = items;

    public int Number { get; }
    public IReadOnlyList<int>? Items { get; }
    public int Stored => Number + 1;
}

/// <summary>Records what the constructor and the setters receive, and calls <see cref="OnCreate"/> before it returns.</summary>
[BsonSourceGenerated]
public sealed class LoggedRecord
{
    private string? _faithful;
    private string? _changed;
    private List<int>? _copied;
    private string? _unreadable;
    private int _plain = 1;
    private int _late = 2;

    [ThreadStatic] public static Action<LoggedRecord>? OnCreate;

    public LoggedRecord(int id, string? faithful, string? changed, List<int>? copied, string? unreadable)
    {
        Id = id;
        _faithful = faithful;
        _changed = changed + "!";
        _copied = copied == null ? null : new List<int>(copied);
        _unreadable = unreadable;
        Log += "ctor(" + id + "," + faithful + "," + changed + "," + copied?.Count + "," + unreadable + ")";
        OnCreate?.Invoke(this);
    }

    public int Id { get; set; }
    public int Plain { get => _plain; set { _plain = value; Log += " Plain=" + value; } }
    public string? Unreadable { get => IsReadable ? _unreadable : throw new InvalidOperationException("not readable"); set { _unreadable = value; Log += " Unreadable=" + value; IsReadable = true; } }
    public List<int>? Copied { get => _copied; set { _copied = value; Log += " Copied=" + value?.Count; } }
    public int Late { get => _late; set { _late = value; Log += " Late=" + value; } }
    public string? Changed { get => _changed; set { _changed = value; Log += " Changed=" + value; } }
    public string? Faithful { get => _faithful; set { _faithful = value; Log += " Faithful=" + value; } }
    [BsonIgnore] public string Log { get; set; } = "";
    [BsonIgnore] public bool IsReadable { get; set; }
}

/// <summary>The same with a type that generated code cannot create directly.</summary>
[BsonSourceGenerated]
public sealed class LoggedOwnerRecord
{
    [ThreadStatic] public static Action? OnCreate;

    private LoggedOwnerRecord() => OnCreate?.Invoke();
    public LoggedOwnerRecord(string unknown) => Name = unknown;

    public int Id { get; private set; }
    public string? Name { get; init; }
}

/// <summary>Its parameters have another order than its properties, which the constructors of the arguments show.</summary>
[BsonSourceGenerated]
public sealed class ArgumentOrderRecord(ArgumentOrderRecord.Part? third, ArgumentOrderRecord.Part? first, int id)
{
    public int Id { get; } = id;
    public Part? First { get; } = first;
    public Part? Second { get; set; }
    public Part? Third { get; } = third;

    public sealed class Part
    {
        [ThreadStatic] public static List<string?>? Created;

        public Part(string? name)
        {
            Name = name;
            Created?.Add(name);
        }

        public string? Name { get; }
    }
}

/// <summary>Its marked constructor takes a computed member, which is stored because of that.</summary>
[BsonSourceGenerated]
public sealed class ComputedParameterRecord
{
    public ComputedParameterRecord() { }
    [BsonCtor] public ComputedParameterRecord(int id, string? computed) { Id = id; Used = "computed " + computed; }

    public int Id { get; set; }
    public string? Text { get; set; } = "initial";
    public string? Computed => Text;
    [BsonIgnore] public string Used { get; set; } = "parameterless";
}

/// <summary>The constructor sets a copy, for which the setter runs only if it is not equal.</summary>
[BsonSourceGenerated]
public sealed class HeldEntityRecord
{
    private ConstructedPoint? _place;
    private InitialValuesPart? _part;

    public HeldEntityRecord(int id, ConstructedPoint? place, InitialValuesPart? part)
    {
        Id = id;
        _place = place == null ? null : place with { };
        _part = part == null ? null : new InitialValuesPart { Text = part.Text, Count = part.Count };
    }

    public int Id { get; set; }
    public ConstructedPoint? Place { get => _place; set { _place = value; Log += " Place"; } }
    public InitialValuesPart? Part { get => _part; set { _part = value; Log += " Part"; } }
    [BsonIgnore] public string Log { get; set; } = "";
}

[BsonSourceGenerated]
public sealed class MarkedConstructorRecord
{
    public MarkedConstructorRecord() { }
    [BsonCtor] public MarkedConstructorRecord(int id) { Id = id; Used = "marked"; }

    public int Id { get; set; }
    public string? Text { get; set; } = "initial";
    [BsonIgnore] public string Used { get; set; } = "parameterless";
}
