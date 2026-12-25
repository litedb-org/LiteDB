using System;
using LiteDB.Engine;

namespace LiteDB.Client.Direct
{
    internal static class DirectHostSettings
    {
        /// <param name="legacyScan">The open engine reads a file whose indexes await migration. Only then does a
        /// joining LegacyIndexScan mean anything: false refuses such a file.</param>
        internal static void RequireCompatible(EngineSettings a, EngineSettings b, string collation, bool legacyScan)
        {
            // A joining facade opens no disk service of its own: refuse its mode here (D-03 opt-in, Shared mode 1).
            b.EffectiveCheckpointSyncs();
            if (legacyScan && b.ReadOnly && !b.LegacyIndexScan) throw LiteEngine.IndexMigrationRequired();
            if (a.Password != b.Password || a.ReadOnly != b.ReadOnly || a.DurableCommits != b.DurableCommits || a.CheckpointSyncs != b.CheckpointSyncs ||
                a.CompactStorage != b.CompactStorage ||
                a.GetCacheSize() != b.GetCacheSize() || a.TransactionPageLimit != b.TransactionPageLimit ||
                a.InitialSize != b.InitialSize || a.IndexMigrationLimitSize != b.IndexMigrationLimitSize ||
                (b.Collation != null && b.Collation.ToString() != collation) || a.Upgrade != b.Upgrade || a.AutoRebuild != b.AutoRebuild ||
                a.RejectInvalidLocalTime != b.RejectInvalidLocalTime || !DirectReadTransform.Matches(a.ReadTransform, b.ReadTransform) ||
                !ReferenceEquals(a.LogStream, b.LogStream) || !ReferenceEquals(a.TempStream, b.TempStream) || !Equals(a.LocalTimeZone, b.LocalTimeZone))
                throw new InvalidOperationException("Incompatible Direct engine settings for an already-open physical database. Close all existing facades before changing settings.");
        }
    }
}
