using System;
using LiteDB.Engine;
using LiteDB.Utils;

namespace LiteDB
{
    public partial class SharedEngine
    {
        public long Rebuild(RebuildOptions options)
        {
            return WriteDatabase(() =>
            {
                var maintenance = _settings.SharedMaintenance?.Invoke();
                var structural = false;
                Exception failure = null;
                try
                {
                    // Publish before inspecting leases: a cached reader may be admitting
                    // without the database mutex and must not accept a replaced file set.
                    _settings.CoordinationSignals?.StructuralBegin();
                    structural = true;
                    if (_readers.OldestVersion().HasValue)
                    {
                        Reachability.Sometimes("refusal:shared-rebuild-with-open-readers");
                        throw new LiteException(0, "Close shared readers before rebuilding the database.");
                    }
                    _handles?.CloseIdle();
                    var rebuilt = false;
                    try
                    {
                        long result;
                        try { result = _engine.Rebuild(options); rebuilt = true; }
                        finally { this.ObserveRebuiltSettings(); }
#if NET8_0_OR_GREATER
                        if (_readers is LiteDB.Client.Shared.SharedMemoryReaders mapped)
                            mapped.Table.Replaced(_engine.ReadVersion);
#endif
                        return result;
                    }
                    catch
                    {
                        // Rebuild can have closed the core before failing. Drain it
                        // before this facade can reuse a disposed or replaced state. One
                        // that was refused before that leaves the core as it was.
                        if (_settings.SharedOneFile && (rebuilt || _engine?.IsOpen != true)) _pin?.RequestRelease(force: true);
                        throw;
                    }
                }
                catch (Exception error) { failure = error; throw; }
                finally
                {
                    try
                    {
                        try
                        {
                            if (structural)
                            {
                                _handles?.CloseIdle();
                                _settings.CoordinationSignals?.StructuralEnd(-1);
                            }
                        }
                        finally { maintenance?.Dispose(); }
                    }
                    // A rebuild that stopped the engine makes these fail too: they do not replace its error (#2803).
                    catch (Exception cleanup) when (failure != null) { failure.Attach(SecondaryFailure.SharedRelease, cleanup); }
                }
            });
        }

    }
}
