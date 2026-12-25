using System.Reflection;
using LiteDB.Client.Shared;
using LiteDB.Engine;

namespace LiteDB.Tests
{
    /// <summary>
    /// The one way tests reach the engine behind a <see cref="LiteDatabase"/>. A database opened
    /// from a Shared connection string holds a <see cref="SharedConnectionLease"/>; this returns
    /// the connection behind it, so tests that inspect the connection see the same object as before.
    /// </summary>
    internal static class DatabaseEngine
    {
        private static readonly FieldInfo EngineField =
            typeof(LiteDatabase).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance);

        /// <summary>The engine field as stored: the lease for a Shared connection string.</summary>
        public static ILiteEngine Held(LiteDatabase db) => (ILiteEngine)EngineField.GetValue(db);

        /// <summary>The engine behind the database, with a Shared connection lease unwrapped.</summary>
        public static ILiteEngine Of(LiteDatabase db) => SharedConnectionLease.Unwrap(Held(db));

        /// <summary>The Shared connection behind the database.</summary>
        public static SharedEngine Shared(LiteDatabase db) => (SharedEngine)Of(db);

        /// <summary>The lease a database opened from a Shared connection string holds.</summary>
        public static SharedConnectionLease Lease(LiteDatabase db) => (SharedConnectionLease)Held(db);
    }
}
