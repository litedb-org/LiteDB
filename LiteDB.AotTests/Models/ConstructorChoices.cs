using System;
using System.Collections.Generic;

#nullable enable
namespace LiteDB.AotTests;

/// <summary>One member for each rule by which the runtime mapper chooses a constructor.</summary>
[BsonSourceGenerated]
public sealed class ConstructorChoices
{
    public int Id { get; set; }
    public PublicBeforeMatching? A { get; set; }
    public MarkedMatching? B { get; set; }
    public MarkedWithoutMatch? C { get; set; }
    public MarkedParameterless? D { get; set; }
    public MarkedNonPublic? E { get; set; }
    public SecondMarkedMatches? F { get; set; }
    public FirstDeclared? G { get; set; }
    public SecondDeclaredMatches? H { get; set; }
    public MatchingBeforeInternal? I { get; set; }
    public InternalWithoutMatch? J { get; set; }
    public PrivateOnly? K { get; set; }
    public ProtectedOnly? L { get; set; }
    public ByFieldName? M { get; set; }
    public ById? N { get; set; }
    public NameBeforeFieldName? O { get; set; }
    public OtherTypes? P { get; set; }
    public WithParams? Q { get; set; }
    public WithDefaults? R { get; set; }
    public PrimaryBeforeExplicit? S { get; set; }
    public ParameterlessBesidePrimary? T { get; set; }
    public ExplicitCopy? U { get; set; }
    public CopyConstructor? V { get; set; }
    public InTwoParts? W { get; set; }
    public PrimaryClass? X { get; set; }
    public MarkedCopy? Y { get; set; }
    public OtherAnnotations? Z { get; set; }

    public DerivedMark? DerivedMarked { get; set; }
    public ObsoleteMarked? Obsolete { get; set; }

    public abstract class Choice
    {
        protected Choice(string used) => Used = used;
        [BsonIgnore] public string Used { get; set; }
        public int X { get; set; } = -1;
        public string? S { get; set; } = "initial";
    }

    public class PublicBeforeMatching : Choice { public PublicBeforeMatching(int x) : base("x") { } public PublicBeforeMatching() : base("()") { } }
    public class MarkedMatching : Choice { public MarkedMatching() : base("()") { } public MarkedMatching(string s) : base("s") { } [BsonCtor] public MarkedMatching(int x) : base("x") { } }
    public class MarkedWithoutMatch : Choice { [BsonCtor] public MarkedWithoutMatch(int unknown) : base("unknown") { } public MarkedWithoutMatch(int x, string s) : base("x,s") { } }
    public class MarkedParameterless : Choice { public MarkedParameterless(int x) : base("x") { } [BsonCtor] public MarkedParameterless() : base("()") { } }
    public class MarkedNonPublic : Choice { [BsonCtor] internal MarkedNonPublic(int x) : base("x") { } public MarkedNonPublic(string s) : base("s") { } }
    public class SecondMarkedMatches : Choice { public SecondMarkedMatches(string s) : base("s") { } [BsonCtor] public SecondMarkedMatches(long x) : base("long") { } [BsonCtor] public SecondMarkedMatches(int x) : base("x") { } }
    public class FirstDeclared : Choice { public FirstDeclared(string s) : base("s") { } public FirstDeclared(int x, string s) : base("x,s") { } }
    public class SecondDeclaredMatches : Choice { public SecondDeclaredMatches(int x, string s, int unknown) : base("unknown") { } public SecondDeclaredMatches(string S, int X) : base("S,X") { } public SecondDeclaredMatches(int x) : base("x") { } }
    public class MatchingBeforeInternal : Choice { internal MatchingBeforeInternal() : base("()") { } public MatchingBeforeInternal(int x) : base("x") { } }
    public class InternalWithoutMatch : Choice { public InternalWithoutMatch(int unknown) : base("unknown") { } internal InternalWithoutMatch() : base("()") { } }
    public class PrivateOnly : Choice { private PrivateOnly() : base("private") { } public static PrivateOnly Create() => new(); }
    public class ProtectedOnly : Choice { protected ProtectedOnly() : base("protected") { } }
    public class ByFieldName : Choice { public ByFieldName(int stored) : base("stored" + stored) { } [BsonField("Stored")] public int Value { get; set; } }
    public class ById : Choice { public ById(int _id) : base("_id" + _id) { } public int Id { get; set; } }
    public class NameBeforeFieldName : Choice { public NameBeforeFieldName(int a) : base("a" + a) { } [BsonField("a")] public int B { get; set; } [BsonField("z")] public int A { get; set; } }

    /// <summary>A parameter of almost the same type is another parameter.</summary>
    public class OtherTypes : Choice
    {
        internal OtherTypes() : base("()") { }
        public OtherTypes(int? x) : base("nullable") { }
        public OtherTypes(in int x) : base("in") { }
        public OtherTypes(ref string s) : base("ref") { }
        public OtherTypes(object s) : base("object") { }
        public OtherTypes(string used, int x) : base("ignored member") { }
        public OtherTypes(int field, string s) : base("field") => Field = field;
        public OtherTypes(int hidden) : base("private member") => Hidden = hidden;
        public int Field;
        private int Hidden { get; set; }
    }

    public class WithParams : Choice { public WithParams(params int[] numbers) : base("params " + (numbers == null ? "null" : numbers.Length.ToString())) { } public int[]? Numbers { get; set; } = [1]; }

    public class WithDefaults : Choice
    {
        public WithDefaults(int x = 4, string? s = "default", int? n = 5, DayOfWeek day = DayOfWeek.Friday, List<int>? list = null, Guid key = default)
            : base(x + "/" + s + "/" + n + "/" + day + "/" + list?.Count + "/" + key) { }
        public int? N { get; set; } = 6;
        public DayOfWeek Day { get; set; } = DayOfWeek.Monday;
        public List<int>? List { get; set; } = [1, 2];
        public Guid Key { get; set; } = new Guid(1, 2, 3, new byte[8]);
    }

    public record PrimaryBeforeExplicit(int X, string? S) { public PrimaryBeforeExplicit(int x) : this(x, "explicit") { } }
    public record ParameterlessBesidePrimary(int X, string? S) { public ParameterlessBesidePrimary() : this(42, "parameterless") { } }
    public sealed record ExplicitCopy(int X) { public ExplicitCopy(ExplicitCopy original) => X = original.X + 1; }
    public class CopyConstructor : Choice { public CopyConstructor(CopyConstructor other) : base("copy " + (other == null)) { } public CopyConstructor(int x) : base("x") { } public CopyConstructor? Other { get; set; } }
    public class MarkedCopy : Choice { public MarkedCopy() : base("()") { } [BsonCtor] public MarkedCopy(MarkedCopy other) : base("copy") { } }

    public class MarkAttribute : BsonCtorAttribute { }
    public class DerivedMark : Choice { public DerivedMark() : base("()") { } public DerivedMark(string s) : base("s") { } [Mark] public DerivedMark(int x) : base("x") { } }
    public class ObsoleteMarked : Choice { public ObsoleteMarked() : base("()") { } [BsonCtor, Obsolete("text", true)] public ObsoleteMarked(int x) : base("x") { } }

    /// <summary>The runtime sees the constructors of the first part first.</summary>
    public partial class InTwoParts : Choice { public InTwoParts(int x) : base("first") { } }
    public partial class InTwoParts { public InTwoParts(string s) : base("second") { } }

    public class PrimaryClass(string? s, int x) : Choice("primary " + s + x) { public PrimaryClass(int x) : this("explicit", x) { } }

#pragma warning disable CS8632
    public class OtherAnnotations : Choice
    {
        public OtherAnnotations(string? s, List<string> texts, Dictionary<string, dynamic> values) : base("annotations") { }
        public List<string?>? Texts { get; set; }
        public Dictionary<string, object?>? Values { get; set; }
    }
#pragma warning restore CS8632
}
