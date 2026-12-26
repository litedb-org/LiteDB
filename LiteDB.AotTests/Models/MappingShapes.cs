#pragma warning disable CS8618 // Members without an initial value are one of the shapes.
using System;
using System.Collections.Generic;

// Every class here with [BsonSourceGenerated] is checked by GeneratedMappingParityTests.
namespace LiteDB.AotTests.Shapes
{
    public enum ByteKind : byte { None, One, Last = 255 }
    public enum SByteKind : sbyte { First = -128, None = 0, One }
    public enum Int16Kind : short { First = -32768, None = 0, One }
    public enum UInt16Kind : ushort { None, One, Last = 65535 }
    public enum Int32Kind { None, One }
    public enum UInt32Kind : uint { None, One, Last = uint.MaxValue }
    public enum Int64Kind : long { First = long.MinValue, None = 0, One }
    public enum UInt64Kind : ulong { None, One, Last = ulong.MaxValue }
    [Flags] public enum FlagsKind { None, One, Two, Four = 4 }

    [BsonSourceGenerated]
    public sealed class EveryScalar
    {
        public int Id { get; set; }
        public bool Bool { get; set; }
        public byte Byte { get; set; }
        public sbyte SByte { get; set; }
        public char Char { get; set; } = 'x';
        public short Int16 { get; set; }
        public ushort UInt16 { get; set; }
        public int Int32 { get; set; }
        public uint UInt32 { get; set; }
        public long Int64 { get; set; }
        public ulong UInt64 { get; set; }
        public float Single { get; set; }
        public double Double { get; set; }
        public decimal Decimal { get; set; }
        public DateTime DateTime { get; set; }
        public DateTimeOffset DateTimeOffset { get; set; }
        public Guid Guid { get; set; }
        public string? String { get; set; }
        public byte[]? Bytes { get; set; }
        public ObjectId? ObjectId { get; set; }
        public List<string>? List { get; set; }
        public string[]? Array { get; set; }
        public Dictionary<string, object?>? Dictionary { get; set; }
    }

    [BsonSourceGenerated]
    public sealed class EveryNullable
    {
        public int Id { get; set; }
        public bool? Bool { get; set; }
        public byte? Byte { get; set; }
        public sbyte? SByte { get; set; }
        public char? Char { get; set; }
        public short? Int16 { get; set; }
        public ushort? UInt16 { get; set; }
        public int? Int32 { get; set; }
        public uint? UInt32 { get; set; }
        public long? Int64 { get; set; }
        public ulong? UInt64 { get; set; }
        public float? Single { get; set; }
        public double? Double { get; set; }
        public decimal? Decimal { get; set; }
        public DateTime? DateTime { get; set; }
        public DateTimeOffset? DateTimeOffset { get; set; }
        public Guid? Guid { get; set; }
        public ByteKind? ByteKind { get; set; }
        public UInt64Kind? UInt64Kind { get; set; }
    }

    [BsonSourceGenerated]
    public sealed class EveryEnum
    {
        public int Id { get; set; }
        public ByteKind Byte { get; set; }
        public SByteKind SByte { get; set; }
        public Int16Kind Int16 { get; set; }
        public UInt16Kind UInt16 { get; set; }
        public Int32Kind Int32 { get; set; }
        public UInt32Kind UInt32 { get; set; }
        public Int64Kind Int64 { get; set; }
        public UInt64Kind UInt64 { get; set; }
        public FlagsKind Flags { get; set; }
    }

    // The value of a missing or null field.
    [BsonSourceGenerated]
    public sealed class InitialValues
    {
        public int Id { get; set; } = 7;
        public int Number { get; set; } = 5;
        public int? Optional { get; set; } = 6;
        public string Text { get; set; } = "initial";
        public List<string> List { get; set; } = new() { "initial" };
        public string[] Array { get; set; } = { "initial" };
        public Dictionary<string, object?> Dictionary { get; set; } = new() { ["initial"] = 1 };
    }

    // IDs by name

    [BsonSourceGenerated] public sealed class NoId { public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class LowerCaseId { public string Text { get; set; } public int id { get; set; } }
    [BsonSourceGenerated] public sealed class UpperCaseId { public string Text { get; set; } public int ID { get; set; } }
    [BsonSourceGenerated] public sealed class OwnType { public string Text { get; set; } public int ownTypeId { get; set; } }
    [BsonSourceGenerated] public sealed class IdBeforeTypeName { public int IdBeforeTypeNameId { get; set; } public int Id { get; set; } }

    public abstract class PersonBase { public int PersonBaseId { get; set; } public string Name { get; set; } }
    [BsonSourceGenerated] public sealed class IdOfBaseName : PersonBase { public int Age { get; set; } }
    [BsonSourceGenerated] public sealed class IdOfBothNames : PersonBase { public int IdOfBothNamesId { get; set; } }

    public abstract class CustomerBase { public int InheritedTypeNameIdId { get; set; } public string Name { get; set; } }
    [BsonSourceGenerated] public sealed class InheritedTypeNameId : CustomerBase { public int Age { get; set; } }
    [BsonSourceGenerated] public sealed class HoldsInheritedTypeNameId { public int Id { get; set; } public InheritedTypeNameId Value { get; set; } public List<IdOfNearestBase> Values { get; set; } }

    public abstract class MiddleBase : PersonBase { public int MiddleBaseId { get; set; } }
    [BsonSourceGenerated] public sealed class IdOfNearestBase : MiddleBase { public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class IdInDerivedClass : PersonBase { public int Id { get; set; } }

    public abstract class IdBase { public int Id { get; set; } }
    [BsonSourceGenerated] public sealed class IdInBase : IdBase { public int IdInBaseId { get; set; } }

    // IDs by attribute

    [BsonSourceGenerated] public sealed class MarkedId { public int Id { get; set; } [BsonId] public int Key { get; set; } }
    [BsonSourceGenerated] public sealed class MarkedIdWithName { [BsonField("other"), BsonId] public int Key { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class ManualId { [BsonId(false)] public int Key { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class ManualIdTwice { [BsonId(true)] public int Key { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class RenamedId { [BsonField("key")] public int Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class FieldNamedId { [BsonField("_id")] public int Key { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class FieldNamedTextId { [BsonField("_id")] public string Key { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class IgnoredId { [BsonIgnore] public string Id { get; set; } public int IgnoredIdId { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class IgnoredMarkedId { [BsonIgnore, BsonId] public string Key { get; set; } public int Id { get; set; } public string Text { get; set; } }

    public abstract class MarkedBase { [BsonId] public virtual int Key { get; set; } }
    [BsonSourceGenerated] public sealed class MarkedInBase : MarkedBase { public int Id { get; set; } }
    [BsonSourceGenerated] public sealed class MarkedInOverriddenBase : MarkedBase { public override int Key { get; set; } public int Id { get; set; } }

    // IDs by type

    [BsonSourceGenerated] public sealed class Int64Id { public long Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class GuidId { public Guid Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class ObjectIdId { public ObjectId Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class StringId { public string Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class BytesId { public byte[] Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class NullableInt32Id { public int? Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class NullableInt64Id { public long? Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class NullableGuidId { public Guid? Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class NullableDateId { public DateTime? Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class UInt32Id { public uint Id { get; set; } public string Text { get; set; } }
    [BsonSourceGenerated] public sealed class EnumId { public Int32Kind Id { get; set; } public string Text { get; set; } }

    // Names

    [BsonSourceGenerated]
    public sealed class FieldNames
    {
        public int Id { get; set; }
        [BsonField("renamed")] public string First { get; set; }
        [BsonField(Name = "named")] public string Second { get; set; }
        [BsonField] public string Fourth { get; set; }
        [BsonField("with \"quotes\" and \\")] public string Fifth { get; set; }
        [BsonField("First")] public string Sixth { get; set; }
        public string @class { get; set; }
        public string 名前 { get; set; }
        public string value { get; set; }
        public string document { get; set; }
        public string entity { get; set; }
    }

    // Inheritance

    public abstract class VirtualBase
    {
        public virtual string Plain { get; set; }
        [BsonField("base")] public virtual string Renamed { get; set; }
        [BsonField("base2")] public virtual string RenamedTwice { get; set; }
        [BsonIgnore] public virtual string Ignored { get; set; }
        public virtual string IgnoredLater { get; set; }
        public abstract int Abstract { get; set; }
        public string OfBase { get; set; }
    }

    public class VirtualMiddle : VirtualBase
    {
        public override string Plain { get; set; }
        [BsonField("middle")] public override string RenamedTwice { get; set; }
        public override int Abstract { get; set; }
        public string OfMiddle { get; set; }
    }

    [BsonSourceGenerated]
    public sealed class Overrides : VirtualMiddle
    {
        public string OfDerived { get; set; }
        public int Id { get; set; }
        public override string Plain { get => base.Plain; set => base.Plain = value; }
        public override string Renamed { get; set; }
        public override string RenamedTwice { get; set; }
        public override string Ignored { get; set; }
        [BsonIgnore] public override string IgnoredLater { get; set; }
    }

    public class IgnoredInBase { public int Id { get; set; } [BsonIgnore] public string Text { get; set; } [BsonIgnore, BsonId] public int Key { get; set; } }
    [BsonSourceGenerated] public sealed class HidesIgnored : IgnoredInBase { public new string Text { get; set; } public new int Key { get; set; } }

    [BsonSourceGenerated] public sealed class IgnoresOthers { public int Id { get; set; } [BsonIgnore] private string Hidden { get; set; } = "x"; [BsonIgnore] public int[] Unsupported { get; set; } public int Field; }

    public sealed class SkipAttribute : BsonIgnoreAttribute { }
    [BsonSourceGenerated] public sealed class IgnoresWithDerivedAttribute { public int Id { get; set; } [Skip] public string Text { get; set; } }

    public interface INamed { string Name { get; set; } }
    [BsonSourceGenerated] public sealed class Implements : INamed { public int Id { get; set; } public string Name { get; set; } }

    // Kinds of classes

    public record RecordBase { public string OfBase { get; set; } }
    [BsonSourceGenerated] public sealed record DerivedRecord : RecordBase { public int Id { get; set; } }
    [BsonSourceGenerated] internal sealed class InternalClass { public int Id { get; set; } public string Text { get; set; } public string Computed => "computed " + Text; }
}

namespace LiteDB.AotTests.Shapes.@class.System
{
    [BsonSourceGenerated] public sealed class @event { public int Id { get; set; } public string Text { get; set; } = ""; public global::System.DateTime Date { get; set; } }
}
