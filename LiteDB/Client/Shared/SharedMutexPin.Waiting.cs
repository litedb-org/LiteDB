using System;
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

        /// <summary>Whether <see cref="WaitReleased"/> threw the close error, so that the caller of an operation has it.</summary>
        public bool Reported => _reported;

        private volatile bool _reported;

        [ThreadStatic] private static bool t_onHolder;
        /// <summary>True on any pin's holder thread.</summary>
        internal static bool OnHolderThread => t_onHolder;
    }
}
