using System;

namespace LiteDB.Engine
{
    public partial class LiteEngine
    {
        internal void ValidateHost() => _state.Validate();
        internal void StopHost(Exception error) => _state.Stop(error);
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
            _monitor = monitor;
            if (_lifetime != null) _lifetime.Owner = _monitor;
            _systemCollections = new Lazy<System.Collections.Generic.Dictionary<string, SystemCollection>>(this.CreateSystemCollections);
            // Last: a call on another thread that sees the new state finds the new services.
            System.Threading.Volatile.Write(ref _state, core._state);
        }

    }
}
