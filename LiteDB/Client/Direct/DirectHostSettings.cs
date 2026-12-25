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
            RequirePassword(a.Password, b.Password);
            var option = FirstDifference(a, b, collation);
            if (option != null) throw new InvalidOperationException("Incompatible Direct engine settings for an already-open physical database: " +
                option + " differs. Close all existing facades before changing settings.");
        }

        /// <summary>The database is open with <paramref name="open"/>: another password fails as an open of the file would.</summary>
        internal static void RequirePassword(string open, string requested)
        {
            if (open == requested) return;
            throw open == null ? LiteException.FileNotEncrypted() : LiteException.InvalidPassword();
        }

        /// <summary>
        /// The first option that an open engine would go on applying differently from what <paramref name="b"/> asks
        /// for, or null. Options that only act while a file is opened, created or converted are not compared, because
        /// the file is open: Upgrade, AutoRebuild, InitialSize, IndexMigrationLimitSize.
        /// </summary>
        internal static string FirstDifference(EngineSettings a, EngineSettings b, string collation) =>
            a.ReadOnly != b.ReadOnly ? nameof(a.ReadOnly) :
            a.DurableCommits != b.DurableCommits ? nameof(a.DurableCommits) :
            a.CheckpointSyncs != b.CheckpointSyncs ? nameof(a.CheckpointSyncs) :
            a.CompactStorage != b.CompactStorage ? nameof(a.CompactStorage) :
            a.GetCacheSize() != b.GetCacheSize() ? nameof(a.CacheSize) :
            a.TransactionPageLimit != b.TransactionPageLimit ? nameof(a.TransactionPageLimit) :
            b.Collation != null && b.Collation.ToString() != collation ? nameof(a.Collation) :
            a.RejectInvalidLocalTime != b.RejectInvalidLocalTime ? nameof(a.RejectInvalidLocalTime) :
            !DirectReadTransform.Matches(a.ReadTransform, b.ReadTransform) ? nameof(a.ReadTransform) :
            !ReferenceEquals(a.LogStream, b.LogStream) ? nameof(a.LogStream) :
            !ReferenceEquals(a.TempStream, b.TempStream) ? nameof(a.TempStream) :
            !Equals(a.LocalTimeZone, b.LocalTimeZone) ? nameof(a.LocalTimeZone) : null;
    }
}
