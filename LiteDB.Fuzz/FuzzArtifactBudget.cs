using System.Collections.Concurrent;

namespace LiteDB.Fuzz;

internal enum FuzzBudgetVerdict
{
    /// <summary>The run may keep writing.</summary>
    Continue,

    /// <summary>The root is over budget because of this run's bytes beyond its scratch allowance: an ARTIFACT_BUDGET finding.</summary>
    Offender,

    /// <summary>The root is over budget although this run's excess did not cause it: stop it like a budget-stopped epoch.</summary>
    Exhausted
}

/// <summary>
/// One artifact budget for a whole fuzz invocation, measured over the artifact root including every run that
/// is still writing, so concurrent runs cannot each grow to the full limit. Each active run has a scratch
/// allowance of <see cref="RunShare"/> (the limit divided by the process slots that can run at once) for the
/// databases a step works on; everything retained plus every active run's bytes beyond its allowance must fit
/// the limit. The root therefore never holds much more than the limit plus one allowance per slot. When the
/// accounted bytes exceed the limit, the largest active run is stopped first, one run at a time. It is reported
/// as the offender only if its own excess is what overflows the limit.
/// </summary>
internal sealed class FuzzArtifactBudget
{
    // One budget per artifact root, shared by every worker and epoch of this invocation.
    private static readonly ConcurrentDictionary<string, FuzzArtifactBudget> Budgets = new(StringComparer.Ordinal);

    private readonly object _sync = new();
    private readonly Dictionary<string, FuzzBudgetVerdict> _active = new(StringComparer.Ordinal);
    private readonly Func<string, long> _size;
    private readonly TimeSpan _refresh;
    private readonly Dictionary<string, long> _activeSizes = new(StringComparer.Ordinal);
    private DateTimeOffset _measuredAt = DateTimeOffset.MinValue;
    private long _used;
    private long _accounted;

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

    /// <summary>Bytes the limit applies to: <see cref="Used"/> minus each active run's scratch allowance.</summary>
    internal long Accounted
    {
        get { lock (_sync) return _accounted; }
    }

    /// <summary>The pre-epoch gate: true when the accounted bytes already reach the whole budget.</summary>
    internal bool Exhausted()
    {
        lock (_sync)
        {
            Measure(force: true);
            return _accounted >= MaxBytes;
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
            if (_accounted <= MaxBytes) return FuzzBudgetVerdict.Continue;

            var largest = _activeSizes
                .OrderByDescending(item => item.Value)
                .ThenBy(item => item.Key, StringComparer.Ordinal)
                .First();
            var excess = Math.Max(0, largest.Value - RunShare);
            _active[largest.Key] = excess > 0 && _accounted - excess <= MaxBytes
                ? FuzzBudgetVerdict.Offender : FuzzBudgetVerdict.Exhausted;
            return _active[directory];
        }
    }

    private void Measure(bool force)
    {
        var now = DateTimeOffset.UtcNow;
        if (!force && now - _measuredAt < _refresh) return;
        _used = _size(Root);
        _accounted = _used;
        _activeSizes.Clear();
        foreach (var path in _active.Keys)
        {
            var size = _size(path);
            _activeSizes[path] = size;
            _accounted -= Math.Min(size, RunShare);
        }
        _measuredAt = now;
    }
}
