using System;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        internal void ValidateHost() => _state.Validate();
        internal void StopHost(Exception error) => _state.Stop(error);
        internal void RefuseExclusiveWait(bool refuse) => _locker.RefuseExclusiveWait(refuse);
        internal bool IndexesOrdered => _header.Pragmas.IndexesOrdered;

        private void CopyHostServices()
        {
            var core = _host.Engine;
            var monitor = core._monitor.CreateOwner();
            _locker = core._locker;
            _disk = core._disk;
            _walIndex = core._walIndex;
            _header = core._header;
            _sortDisk = core._sortDisk;
            _sequences = core._sequences;
            // A full fence between this write and the look at the mark of a Dispose, which sets it and then reads the
            // monitor: one of the two sees the other.
            System.Threading.Interlocked.Exchange(ref _monitor, monitor);
            if (System.Threading.Volatile.Read(ref _disposing) != 0) monitor.Refuse();
            if (_lifetime != null) _lifetime.Owner = _monitor;
            _systemCollections = new Lazy<System.Collections.Generic.Dictionary<string, SystemCollection>>(this.CreateSystemCollections);
#if TESTING
            BeforeStatePublished?.Invoke();
#endif
            // Last: a call on another thread that sees the new state finds the new services. One that still has
            // the old state can find them too: it looks at its state again once it is admitted (EnterTransaction).
            System.Threading.Volatile.Write(ref _state, core._state);
        }

        /// <summary>This engine's state now: a rebuild that opens the engine again replaces it.</summary>
        internal EngineState State => _state;

        private int _disposing;

        /// <summary>This thread is in a callback of the call that another thread's running Dispose waits for.</summary>
        private bool LeavesDispose() => _host?.MaintainedHere == true | _state.LeavesClose();

#if TESTING
        /// <summary>The new services of this facade are set, its new state is not.</summary>
        internal System.Action BeforeStatePublished;

        /// <summary>A call has read this facade's state, and none of its services yet.</summary>
        internal System.Action AfterStateRead;
#endif
    }
}
