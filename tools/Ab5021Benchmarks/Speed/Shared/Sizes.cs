namespace SpeedReport;

/// <summary>Operations per timed window. Chosen so that the shortest loops take tens of milliseconds.</summary>
internal sealed record Sizes
{
    /// <summary>Documents in the collection the reads use.</summary>
    public int Seed { get; init; } = 10_000;

    /// <summary>Lookups by id, by parameter and by LINQ.</summary>
    public int Points { get; init; } = 5_000;

    /// <summary>Lookups that write a new literal value into the expression text each time.</summary>
    public int Literals { get; init; } = 500;

    /// <summary>Filters, counts, sorts and projections over the whole collection.</summary>
    public int Scans { get; init; } = 20;
    public int FullReads { get; init; } = 5;

    /// <summary>Writes with one automatic transaction each.</summary>
    public int Singles { get; init; } = 1_000;

    /// <summary>Documents in one explicit bulk transaction.</summary>
    public int Bulk { get; init; } = 10_000;

    public static Sizes For(string set, bool smoke)
    {
        if (smoke) return new Sizes { Seed = 300, Points = 20, Literals = 10, Scans = 2, FullReads = 1, Singles = 20, Bulk = 50 };
        return set switch
        {
            "small" => new Sizes { Points = 10_000, FullReads = 10, Singles = 2_000, Bulk = 20_000 },
            "medium" => new Sizes { Points = 10_000, Singles = 2_000 },
            "heavy" => new Sizes { Scans = 8, FullReads = 3, Bulk = 3_000 },
            "lookup" => new Sizes(),
            "commit" => new Sizes { Singles = 2_000, Bulk = 3_000 },
            "fields" => new Sizes(),
            _ => throw new ArgumentException("Unknown --set: " + set)
        };
    }
}
