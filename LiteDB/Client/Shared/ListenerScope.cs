using System;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// A listener of event 6 or 7 may use the database. While the disk still fails, its own close fails too, and a
    /// report of that would call the listener again inside itself, without end. So what a listener does with the database
    /// it was told about raises neither event, also on threads and tasks that it starts, until it returns.
    /// </summary>
    internal sealed class ListenerScope
    {
        // Flows to the threads and tasks that the listener starts.
        private static readonly AsyncLocal<ListenerScope> s_current = new AsyncLocal<ListenerScope>();

        private readonly object _database;
        private readonly ListenerScope _outer;
        // A thread that the listener started can outlive it. What fails there later is news again.
        private volatile bool _returned;

        private ListenerScope(object database, ListenerScope outer)
        {
            _database = database;
            _outer = outer;
        }

        /// <summary>A listener that was told about this database runs, and it caused what happens here.</summary>
        internal static bool Covers(EngineSettings settings)
        {
            var database = Key(settings);
            for (var scope = s_current.Value; scope != null; scope = scope._outer)
                if (!scope._returned && Equals(scope._database, database)) return true;
            return false;
        }

        /// <summary>Raise an event about a database, unless a listener that was told about this database causes it.</summary>
        internal static void Run(EngineSettings settings, Action raise)
        {
            if (Covers(settings)) return;
            var outer = s_current.Value;
            var mine = new ListenerScope(Key(settings), outer);
            s_current.Value = mine;
            try { raise(); }
            finally
            {
                mine._returned = true;
                s_current.Value = outer;
            }
        }

        // A listener knows a database by its file name. Databases in memory share one, so they count as the same.
        private static object Key(EngineSettings settings) =>
            string.IsNullOrEmpty(settings.Filename) ? settings.DataStream : (object)settings.Filename;
    }
}
