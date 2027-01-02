using System;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        private void OpenWithReadOnlyFallback(EngineSettings settings)
        {
            // A caller's stream that cannot be written is never repaired, migrated or checkpointed.
            if (!settings.ReadOnly && !settings.ReadOnlyStorage &&
                (settings.DataStream?.CanWrite == false || settings.LogStream?.CanWrite == false))
            {
                _settings = settings.Clone();
                _settings.ReadOnlyStorage = true;
            }

            try
            {
                this.Open();
            }
            catch (ReadOnlyOpenRequiredException)
            {
                // Keep retry flags on an engine-owned copy, including explicit ReadOnlyStorage settings.
                if (ReferenceEquals(_settings, settings)) _settings = settings.Clone();
                _settings.ReadOnly = true;
                _settings.LegacyIndexScan = true;
                this.Open();
            }
            catch (Exception ex) when (this.CanOpenWithoutRebuild(ex))
            {
                _computedRebuildPostponed = true;
                this.Open();
                // Only its checkpoint may have failed; then the log had the rebuild.
                if (this.ComputedIndexesOutdated) this.PostponeComputedRebuild(ex);
            }
        }
    }
}
