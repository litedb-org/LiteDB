using System.Collections.Concurrent;

namespace LiteDB.Fuzz;

internal enum FuzzBudgetVerdict
{
    /// <summary>The run may keep writing.</summary>
    Continue,

    /// <summary>The root is over budget and this run holds more than its fair share: an ARTIFACT_BUDGET finding.</summary>
    Offender,

    /// <summary>The root is over budget although this run stayed within its share: stop it like a budget-stopped epoch.</summary>
    Exhausted
}

/// <summary>
/// One artifact budget for a whole fuzz invocation. It measures the artifact root, including every run that
/// is still writing, so concurrent runs cannot each grow to the full limit. When the root exceeds the limit,
/// the largest active run is stopped first, one run at a time; it is reported as the offender only if it holds
/// more than <see cref="RunShare"/> (the limit divided by the process slots that can run at once).
/// </summary>
internal sealed class FuzzArtifactBudget
{
    // One budget per artifact root, shared by every worker and epoch of this invocation.
    private static readonly ConcurrentDictionary<string, FuzzArtifactBudget> Budgets = new(StringComparer.Ordinal);

    private readonly object _sync = new();
    private readonly Dictionary<string, FuzzBudgetVerdict> _active = new(StringComparer.Ordinal);
    private readonly Func<string, long> _size;
    private readonly TimeSpan _refresh;
    private DateTimeOffset _measuredAt = DateTimeOffset.MinValue;
    private long _used;

    internal FuzzArtifactBudget(string root, long maxBytes, int slots,
        Func<string, long> size = null, TimeSpan? refresh = null)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (slots <= 0) throw new ArgumentOutOfRangeException(nameof(slots));
        Root = root;
        MaxBytes = maxBytes;
        RunShare = maxBytes / slots;
        _size = size ?? FuzzArtifacts.DirectorySize;
        _refresh = refresh ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>The invocation's budget for <paramref name="options"/>' artifact root; null when disabled.</summary>
    internal static FuzzArtifactBudget For(FuzzOptions options, int slots) => options.MaxArtifactBytes <= 0 ? null :
        Budgets.GetOrAdd(Path.GetFullPath(options.ArtifactDirectory),
            root => new FuzzArtifactBudget(root, options.MaxArtifactBytes, slots));

    internal string Root { get; }
    internal long MaxBytes { get; }
    internal long RunShare { get; }

    /// <summary>Bytes under the root at the last measurement, active runs included.</summary>
    internal long Used
    {
        get { lock (_sync) return _used; }
    }

    /// <summary>The pre-epoch gate: true when the root already holds the whole budget.</summary>
    internal bool Exhausted()
    {
        lock (_sync)
        {
            Measure(force: true);
            return _used >= MaxBytes;
        }
    }

    internal void Register(string directory)
    {
        lock (_sync) _active[directory] = FuzzBudgetVerdict.Continue;
    }

    /// <summary>Remove a finished run; call it after any cleanup, so the next measurement sees what remains.</summary>
    internal void Unregister(string directory)
    {
        lock (_sync)
        {
            if (_active.Remove(directory)) _measuredAt = DateTimeOffset.MinValue;
        }
    }

    internal FuzzBudgetVerdict Poll(string directory)
    {
        lock (_sync)
        {
            if (!_active.TryGetValue(directory, out var verdict)) return FuzzBudgetVerdict.Continue;
            if (verdict != FuzzBudgetVerdict.Continue) return verdict;
            // A run that is already being stopped frees its bytes first; judge the root again after that.
            if (_active.Values.Any(value => value != FuzzBudgetVerdict.Continue)) return FuzzBudgetVerdict.Continue;
            Measure(force: false);
            if (_used <= MaxBytes) return FuzzBudgetVerdict.Continue;

            var largest = _active.Keys
                .Select(path => (Path: path, Size: _size(path)))
                .OrderByDescending(item => item.Size)
                .ThenBy(item => item.Path, StringComparer.Ordinal)
                .First();
            _active[largest.Path] = largest.Size > RunShare ? FuzzBudgetVerdict.Offender : FuzzBudgetVerdict.Exhausted;
            return _active[directory];
        }
    }

    private void Measure(bool force)
    {
        var now = DateTimeOffset.UtcNow;
        if (!force && now - _measuredAt < _refresh) return;
        _used = _size(Root);
        _measuredAt = now;
    }
}
