using System.Linq.Expressions;

namespace AllocationReport;

/// <summary>
/// LINQ predicates as user code writes them. Each factory call builds a fresh expression tree with
/// a captured value, exactly like an inline lambda at a call site, so tree construction and LINQ
/// translation are part of the measured cost of the typed APIs.
/// </summary>
internal sealed class TypedQueries<T>
{
    public required Func<int, Expression<Func<T, bool>>> KeyEquals { get; init; }
    public required Func<int, Expression<Func<T, bool>>> ValueAtLeast { get; init; }
    public required Func<int, int, Expression<Func<T, bool>>> KeyRange { get; init; }
    public required Func<Expression<Func<T, int>>> ValueOf { get; init; }
    public required Func<T, int> Id { get; init; }
    public required Func<T, int> Value { get; init; }
}

internal static class Queries
{
    public static readonly TypedQueries<SmallEntity> Small = new()
    {
        KeyEquals = k => x => x.Key == k,
        ValueAtLeast = v => x => x.Value >= v,
        KeyRange = (lo, hi) => x => x.Key >= lo && x.Key < hi,
        ValueOf = () => x => x.Value,
        Id = x => x.Id,
        Value = x => x.Value
    };

    public static readonly TypedQueries<MediumEntity> Medium = new()
    {
        KeyEquals = k => x => x.Key == k,
        ValueAtLeast = v => x => x.Value >= v,
        KeyRange = (lo, hi) => x => x.Key >= lo && x.Key < hi,
        ValueOf = () => x => x.Value,
        Id = x => x.Id,
        Value = x => x.Value
    };

    public static readonly TypedQueries<HeavyEntity> Heavy = new()
    {
        KeyEquals = k => x => x.Key == k,
        ValueAtLeast = v => x => x.Value >= v,
        KeyRange = (lo, hi) => x => x.Key >= lo && x.Key < hi,
        ValueOf = () => x => x.Value,
        Id = x => x.Id,
        Value = x => x.Value
    };
}
