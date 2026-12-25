using System;
using System.Runtime.CompilerServices;

namespace LiteDB
{
    /// <summary>
    /// Ends recursion over nested documents and arrays with a <see cref="LiteException"/> before the thread's
    /// stack overflows, which would end the process. Released versions stored documents of any depth, and those
    /// are still read. Enter each container, and call <see cref="Exit"/> when <see cref="Enter"/> returned true.
    /// </summary>
    internal static class NestingGuard
    {
        /// <summary>
        /// Containers still allowed once the runtime reports a low stack (128 KB left, 64 KB on 32-bit). A thread
        /// that starts with less than that must still handle ordinary documents, so the report alone is no reason to refuse.
        /// </summary>
        internal const int LowStackLevels = 64;

        [ThreadStatic]
        private static int _lowStackLevels;

        internal static bool Enter()
        {
            if (_lowStackLevels == 0 && HasStack()) return false;

            if (_lowStackLevels >= LowStackLevels) throw LiteException.DocumentNestingStack();

            _lowStackLevels++;

            return true;
        }

        internal static void Exit() => _lowStackLevels--;

        private static bool HasStack()
        {
#if NETSTANDARD2_0
            try
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return true;
            }
            catch (InsufficientExecutionStackException)
            {
                return false;
            }
#else
            return RuntimeHelpers.TryEnsureSufficientExecutionStack();
#endif
        }
    }
}
