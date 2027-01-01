using System;
using System.Threading;
using LiteDB.Engine;

namespace LiteDB.Client.Shared
{
    /// <summary>
    /// A listener of event 7 may use the database. While the disk still fails, its own close fails too, and a report
    /// of that would call the listener again inside itself, without end. So what a listener does with the database it
    /// was told about raises neither event 6 nor 7, also on threads and tasks that it starts, until it returns. An event
    /// 6 says nothing about a close: event 7 may still follow it.
    /// </summary>
    internal sealed class ListenerScope
    {
        // The same database can have several names, and a stream none. Real listeners do not come near this depth.
        internal const int MAX_DEPTH = 8;

        // Flows to the threads and tasks that the listener starts.
        private static readonly AsyncLocal<ListenerScope> s_current = new AsyncLocal<ListenerScope>();

        private readonly ListenerScope _outer;
        private readonly bool _checkpoint;
        // Null once the listener returned. A thread that it started can outlive it: what fails there later is news.
        private volatile object _database;

        private ListenerScope(object database, bool checkpoint, ListenerScope outer)
        {
            _database = database;
            _checkpoint = checkpoint;
            _outer = outer;
        }

        /// <summary>A running listener that was told about this database caused what happens here.</summary>
        /// <param name="settings">The settings of the engine that failed.</param>
        /// <param name="checkpoint">Event 6 would report it, not event 7.</param>
        internal static bool Covers(EngineSettings settings, bool checkpoint)
        {
            var database = Key(settings);
            var depth = 0;
            for (var scope = Running(s_current.Value); scope != null; scope = Running(scope._outer))
                if (++depth == MAX_DEPTH || ((checkpoint || !scope._checkpoint) && Equals(scope._database, database))) return true;
            return false;
        }

        /// <summary>Raise event 6 or 7 about a database, unless a listener that was told about this database causes it.</summary>
        internal static void Run(EngineSettings settings, bool checkpoint, Action raise)
        {
            if (Covers(settings, checkpoint)) return;
            var before = s_current.Value;
            var mine = new ListenerScope(Key(settings), checkpoint, Running(before));
            s_current.Value = mine;
            try { raise(); }
            finally
            {
                mine._database = null;
                s_current.Value = before;
            }
        }

        // Work that goes on after its listener must not collect the scopes of every retry.
        private static ListenerScope Running(ListenerScope scope)
        {
            while (scope != null && scope._database == null) scope = scope._outer;
            return scope;
        }

        // A listener knows a database by its file name. Databases in memory share one, so they count as the same.
        private static object Key(EngineSettings settings) =>
            string.IsNullOrEmpty(settings.Filename) ? settings.DataStream ?? (object)"" : settings.Filename;
    }
}
