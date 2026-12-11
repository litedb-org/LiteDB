using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using LiteDB.Client.Shared;
using LiteDB.Utils;

namespace LiteDB
{
    /// <summary>
    /// Dispose returns only after the pins of this connection have finished releasing.
    /// A pin's holder thread closes the engine, releases the main mutex and, for a writer
    /// tenure, drops its participant reference afterwards. When that reference is the
    /// participant's last, the final close (checkpoint, retirement, native admission and lock
    /// release) runs on the holder thread. Without this wait the last Dispose could return
    /// while that close was still to come, and an in-process Direct open, a copy or a delete
    /// of the file right after Dispose failed intermittently.
    /// </summary>
    public partial class SharedEngine
    {
        // Pins whose holder started closing (ClosePinEngine ran) and may still be releasing:
        // a tenure that ended on its own, for a waiter or on its limits. Guarded by _useLock.
        private readonly List<SharedMutexPin> _endingPins = new List<SharedMutexPin>();
        // The live pin a Dispose from inside one of this connection's own calls had to leave
        // to its holder; the outermost call waits for it when it returns.
        private SharedMutexPin _deferredPin;

        /// <summary>Under _useLock, on the holder thread, as the pin starts to close.</summary>
        private void NoteEndingPin(SharedMutexPin pin)
        {
            _endingPins.RemoveAll(ended => ended.WaitEnded(TimeSpan.Zero));
            _endingPins.Add(pin);
        }

        /// <summary>
        /// Wait, bounded by <see cref="DisposeCallWait"/>, until every pin of this connection that
        /// started closing has released, and the pin left by a deferred Dispose too. What remains
        /// of such a release is local to this process: the rest of the pin's engine close, the
        /// mutex release and dropping one participant reference, plus the final close when that
        /// reference is the last. None of it takes a lock a caller can hold: the holder needs
        /// _useLock, which no caller holds here, and the table's private gate; the final close
        /// takes the main and bootstrap mutexes only when no connection of this process is left,
        /// so no caller of this process can hold them. Past the bound Dispose returns anyway; the
        /// holder finishes the close when it can, and until then the participant stays attached.
        /// The holder thread itself is skipped: it can never wait for its own release.
        /// </summary>
        private void AwaitPinsReleased(SharedMutexPin deferred = null)
        {
            var pins = new List<SharedMutexPin>();
            if (deferred != null) pins.Add(deferred);
            lock (_useLock)
            {
                pins.AddRange(_endingPins);
                _endingPins.Clear();
            }
            var waited = Stopwatch.StartNew();
            var current = Thread.CurrentThread;
            foreach (var pin in pins)
            {
                if (pin.IsHolder(current)) continue;
                var remaining = DisposeCallWait - waited.Elapsed;
                if (pin.WaitEnded(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero)) continue;
                Reachability.Sometimes("maintenance:shared-dispose-pin-release-bound");
                return;
            }
        }

        /// <summary>
        /// The deferred part of a Dispose made from inside one of this connection's calls, run
        /// when the outermost call returns. With a live pin its holder closes the engine and
        /// the native resources itself; otherwise this thread does, as Dispose would have.
        /// </summary>
        private void CompleteDeferredDispose()
        {
            var pin = Interlocked.Exchange(ref _deferredPin, null);
            if (pin != null)
            {
                this.AwaitPinsReleased(pin);
                return;
            }
            this.AwaitPinsReleased();
            this.WaitForAdmittedCalls();
            this.DisposeOwnedResources();
        }
    }
}
