using System;
using System.Threading;
using System.Collections.Generic;
using LiteDB.Utils;

namespace LiteDB.Engine
{
    // Callback-free state retained with the storage transaction. Host close can
    // drain a public call without rooting its handle, mapper or facade graph.
    internal sealed class HandleCallLifetime
    {
        private readonly object _gate = new object();
        private bool _running, _closing;
        internal bool Running { get { using (UninterruptedLock.Enter(_gate)) return _running; } }
        internal void Enter()
        {
            using (UninterruptedLock.Enter(_gate))
            {
                if (_closing) throw LiteException.EngineDisposed();
                if (_running) throw new InvalidOperationException("Overlapping handle storage operation.");
                _running = true;
            }
        }
        internal void Exit()
        {
            using (UninterruptedLock.Enter(_gate)) { _running = false; Monitor.PulseAll(_gate); }
        }
        internal void Refuse() { using (UninterruptedLock.Enter(_gate)) _closing = true; }
    }

    // Independent of the transaction registry: a terminal call can unregister its
    // transaction before finishing cleanup. The host still waits for that call.
    internal sealed class HandleOperationRegistry
    {
        private readonly HashSet<HandleCallLifetime> _calls = new HashSet<HandleCallLifetime>();
        private bool _closing;
        internal void Enter(HandleCallLifetime call)
        {
            using (UninterruptedLock.Enter(_calls))
            {
                if (_closing) throw LiteException.EngineDisposed();
                call.Enter();
                _calls.Add(call);
            }
        }
        internal void Exit(HandleCallLifetime call)
        {
            using (UninterruptedLock.Enter(_calls)) { call.Exit(); _calls.Remove(call); Monitor.PulseAll(_calls); }
        }
        internal bool Running { get { using (UninterruptedLock.Enter(_calls)) return _calls.Count != 0; } }
        internal bool Refused { get { using (UninterruptedLock.Enter(_calls)) return _closing; } }
        internal void Refuse() { using (UninterruptedLock.Enter(_calls)) _closing = true; }
        internal void Drain()
        {
            using (UninterruptedLock.Enter(_calls)) UninterruptedLock.WaitUntil(_calls, () => _calls.Count == 0);
        }
    }
}
