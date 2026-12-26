using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using LiteDB.Utils;

namespace LiteDB.Client.Shared
{
    /// <summary>Who may wait for the end of the tenure.</summary>
    internal sealed partial class SharedMutexPin
    {
        /// <summary>
        /// True when the pin ends without waiting on the calling thread, so the
        /// caller may block until it is released.
        /// </summary>
        public bool CanWaitFrom(Thread thread)
        {
            using (UninterruptedLock.Enter(_sync))
            {
                if (ReferenceEquals(thread, this.Owner) && _operations > 0) return false;
                return _forced || _holds == 0;
            }
        }

        /// <summary>
        /// True while an operation of <paramref name="thread"/> runs under this pin. The
        /// holder cannot release before it completes, even when forced.
        /// </summary>
        public bool IsOperatingOn(Thread thread)
        {
            using (UninterruptedLock.Enter(_sync)) return ReferenceEquals(thread, this.Owner) && _operations > 0;
        }

        /// <summary>True on the holder thread itself, which can never wait for its own release.</summary>
        public bool IsHolder(Thread thread) => ReferenceEquals(thread, _holder);

        /// <summary>
        /// Wait up to <paramref name="timeout"/> until the holder has closed, released the mutex and
        /// (a writer tenure) its participant reference. Unlike <see cref="WaitReleased"/> it reports
        /// nothing: the close error of a pin that ended on its own is not this caller's.
        /// </summary>
        public bool WaitEnded(TimeSpan timeout) => UninterruptedLock.Wait(_released, timeout);

        /// <summary>Whether <see cref="WaitReleased"/> threw the close error, so that the caller of an operation has it.</summary>
        public bool Reported => _reported;

        private volatile bool _reported;

        /// <summary>Wait until the holder closed the engine and released the mutex.</summary>
        public void WaitReleased()
        {
            UninterruptedLock.Wait(_released);
            if (_error == null) return;
            _reported = true;
            ExceptionDispatchInfo.Capture(_error).Throw();
        }

        [ThreadStatic] private static bool t_onHolder;
        /// <summary>True on any pin's holder thread.</summary>
        internal static bool OnHolderThread => t_onHolder;
    }
}
