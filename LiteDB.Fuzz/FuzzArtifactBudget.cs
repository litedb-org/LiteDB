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
/// the limit. Between two polls the root can hold more, by what the runs write in that time. When the
/// accounted bytes exceed the limit, the largest active run is stopped first, one run at a time. It is reported
/// as the offender only if its own excess is what overflows the limit.
/// </summary>
internal sealed class FuzzArtifactBudget
{
    // One budget per artifact root, shared by every worker and epoch of this invocation.
    private static readonly ConcurrentDictionary<string, FuzzArtifactBudget> Budgets = new(StringComparer.Ordinal);

    private readonly object _sync = new();
    private readonly Dictionary<string, FuzzBudgetVerdict> _active = new(StringComparer.Ordinal);
    private readonly Func<string, IEnumerable<(string Path, long Length)>> _files;
    private readonly TimeSpan _refresh;
    private readonly Dictionary<string, long> _activeSizes = new(StringComparer.Ordinal);
    // Corpus/replay runs: bounded, never stopped or blamed, but their bytes and allowance count like a run's.
    private readonly HashSet<string> _exempt = new(StringComparer.Ordinal);
    private long _exemptExcess;
    // Bytes of the polled runs beyond their allowances: a poll stops the run that causes an overflow.
    private long _activeExcess;
    private DateTimeOffset _measuredAt = DateTimeOffset.MinValue;
    private long _used;
    private long _accounted;

    /// <param name="files">Lists every file under the root with its length (tests inject one).</param>
    internal FuzzArtifactBudget(string root, long maxBytes, int slots,
        Func<string, IEnumerable<(string Path, long Length)>> files = null, TimeSpan? refresh = null)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (slots <= 0) throw new ArgumentOutOfRangeException(nameof(slots));
        Root = Normalize(root);
        MaxBytes = maxBytes;
        RunShare = maxBytes / slots;
        _files = files ?? ListFiles;
        _refresh = refresh ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>
    /// The invocation's budget for <paramref name="options"/>' artifact root: enforced when the options set
    /// <see cref="FuzzOptions.MaxArtifactBytes"/>, tracked only for a corpus run under its parent's budget
    /// (<see cref="FuzzOptions.TrackedArtifactBytes"/>); null when neither applies. One instance per
    /// (root, limit, slots), so every worker of an invocation and its corpus runs share it.
    /// </summary>
    internal static FuzzArtifactBudget For(FuzzOptions options, int slots)
    {
        var limit = options.MaxArtifactBytes > 0 ? options.MaxArtifactBytes : options.TrackedArtifactBytes;
        if (limit <= 0) return null;
        var root = Path.GetFullPath(options.ArtifactDirectory);
        return Budgets.GetOrAdd($"{root}|{limit}|{slots}", _ => new FuzzArtifactBudget(root, limit, slots));
    }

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

    /// <summary>
    /// The pre-epoch gate: true when the bytes outside every tracked run already reach the whole budget. A
    /// running run's excess does not close it: if it overflows the root, that run's poll stops it and frees its
    /// bytes, and a shard that starts an epoch meanwhile must not be ended for another run's overflow.
    /// </summary>
    internal bool Exhausted()
    {
        lock (_sync)
        {
            Measure(force: true);
            return _accounted - _exemptExcess - _activeExcess >= MaxBytes;
        }
    }

    /// <param name="exempt">A corpus or replay run: counted with its allowance, never stopped or blamed.</param>
    internal void Register(string directory, bool exempt = false)
    {
        directory = Normalize(directory);
        lock (_sync)
        {
            if (exempt) _exempt.Add(directory);
            else _active[directory] = FuzzBudgetVerdict.Continue;
            _measuredAt = DateTimeOffset.MinValue;
        }
    }

    /// <summary>
    /// A finished run awaiting cleanup (a passed epoch before it is merged and pruned): it keeps its
    /// allowance like a corpus run, but is no longer polled, stopped or blamed. Unregister it afterwards.
    /// </summary>
    internal void Retire(string directory)
    {
        directory = Normalize(directory);
        lock (_sync)
        {
            if (!_active.Remove(directory)) return;
            _exempt.Add(directory);
            // The cached measurement counted it as a candidate without its exemption; measure again.
            _measuredAt = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Remove a finished run; call it after any cleanup, so the next measurement sees what remains.</summary>
    internal void Unregister(string directory)
    {
        directory = Normalize(directory);
        lock (_sync)
        {
            if (_active.Remove(directory) | _exempt.Remove(directory)) _measuredAt = DateTimeOffset.MinValue;
        }
    }

    internal FuzzBudgetVerdict Poll(string directory)
    {
        directory = Normalize(directory);
        lock (_sync) return PollActive(directory);
    }

    /// <summary>
    /// The last judgement of a run that ended and keeps everything it wrote. <see cref="Poll"/> may put a run off
    /// while a larger one is stopped, because it is polled again; here nothing follows. So the run is also judged
    /// as if every other active run had freed its excess: only its own excess can count against it. A run that
    /// passes stops being active in the same step, so the next judgement counts its bytes as retained.
    /// </summary>
    internal FuzzBudgetVerdict JudgeFinished(string directory)
    {
        directory = Normalize(directory);
        lock (_sync)
        {
            if (!_active.ContainsKey(directory)) return FuzzBudgetVerdict.Continue;
            Measure(force: true);
            var verdict = PollActive(directory);
            if (verdict != FuzzBudgetVerdict.Continue) return verdict;
            var excess = Math.Max(0, _activeSizes[directory] - RunShare);
            var retained = _accounted - _exemptExcess - _activeExcess;
            if (excess > 0 && retained + excess > MaxBytes)
                return _active[directory] = retained <= MaxBytes ? FuzzBudgetVerdict.Offender : FuzzBudgetVerdict.Exhausted;
            _active.Remove(directory);
            _measuredAt = DateTimeOffset.MinValue;
            return FuzzBudgetVerdict.Continue;
        }
    }

    private FuzzBudgetVerdict PollActive(string directory)
    {
        if (!_active.TryGetValue(directory, out var verdict)) return FuzzBudgetVerdict.Continue;
        if (verdict != FuzzBudgetVerdict.Continue) return verdict;
        // A run that is already being stopped frees its bytes first; judge the root again after that.
        if (_active.Values.Any(value => value != FuzzBudgetVerdict.Continue)) return FuzzBudgetVerdict.Continue;
        Measure(force: false);
        // Overflow that only exempt corpus runs' excess causes stops nobody: those runs are bounded
        // replays, and no budgeted run caused it.
        if (_accounted - _exemptExcess <= MaxBytes) return FuzzBudgetVerdict.Continue;

        var largest = _activeSizes
            .OrderByDescending(item => item.Value)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .First();
        var excess = Math.Max(0, largest.Value - RunShare);
        _active[largest.Key] = excess > 0 && _accounted - _exemptExcess - excess <= MaxBytes
            ? FuzzBudgetVerdict.Offender : FuzzBudgetVerdict.Exhausted;
        return _active[directory];
    }

    private void Measure(bool force)
    {
        var now = DateTimeOffset.UtcNow;
        if (!force && now - _measuredAt < _refresh) return;
        // One traversal: each file's observed length counts toward the root and toward its run, so a
        // step database deleted between two separate reads cannot inflate the accounted bytes.
        var runs = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var path in _active.Keys.Concat(_exempt)) runs[path] = 0;
        _used = 0;
        foreach (var (path, length) in _files(Root))
        {
            _used += length;
            var relative = Path.GetRelativePath(Root, path);
            var separator = relative.IndexOfAny(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar });
            if (separator <= 0) continue;
            var run = Path.Combine(Root, relative[..separator]);
            if (runs.ContainsKey(run)) runs[run] += length;
        }
        _accounted = _used;
        _activeSizes.Clear();
        _exemptExcess = 0;
        _activeExcess = 0;
        foreach (var (path, size) in runs)
        {
            _accounted -= Math.Min(size, RunShare);
            var excess = Math.Max(0, size - RunShare);
            if (_active.ContainsKey(path))
            {
                _activeSizes[path] = size;
                _activeExcess += excess;
            }
            else _exemptExcess += excess;
        }
        _measuredAt = now;
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Files under <paramref name="root"/>; files and directories that vanish while listing are skipped.</summary>
    private static IEnumerable<(string Path, long Length)> ListFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            var directory = pending.Pop();
            string[] files, directories;
            try
            {
                files = Directory.GetFiles(directory);
                directories = Directory.GetDirectories(directory);
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            foreach (var child in directories) pending.Push(child);
            foreach (var file in files)
            {
                long length;
                try { length = new FileInfo(file).Length; }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                yield return (file, length);
            }
        }
    }
}
